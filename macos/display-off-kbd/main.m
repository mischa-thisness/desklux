// display-off-kbd — Turn off macOS displays while keeping Mac awake,
// suppressing pointer/trackpad/mouse wake so ONLY a real keyboard press
// (or Touch ID / hardware button / screen unlock) wakes them.
//
// Works reliably even when:
//   - macOS Lock Screen / loginwindow Secure Event Input blocks CGEventTap & IOHID keyboard callbacks
//   - WindowServer swallows the first waking keystroke before CGEventTap sees it
//   - External USB keyboards (e.g. Keychron Q12 HE) suspend/re-enumerate overnight
//   - DriverKit mice (e.g. Keychron Ultra-Link 8K) or built-in trackpad (AppleMultitouchDevice) tickle WindowServer
//
// Build:
//   clang -fobjc-arc -O2 -Wall -Wextra -Werror \
//     -framework Cocoa -framework IOKit -framework CoreGraphics -framework ApplicationServices \
//     -o ~/.local/bin/display-off-kbd main.m

#import <Cocoa/Cocoa.h>
#import <CoreGraphics/CoreGraphics.h>
#import <IOKit/hid/IOHIDManager.h>
#import <IOKit/pwr_mgt/IOPMLib.h>
#import <ApplicationServices/ApplicationServices.h>
#import <errno.h>
#import <fcntl.h>
#import <libproc.h>
#import <limits.h>
#import <signal.h>
#import <spawn.h>
#import <stdlib.h>
#import <string.h>
#import <sys/stat.h>
#import <unistd.h>

extern char **environ;

// Pid, keep-awake and log files live in a private per-user directory (<per-user temp dir>/DeskLux,
// mode 0700), not in /tmp, and are opened with O_NOFOLLOW: another account cannot plant a pid file
// for us to signal or a symlink that makes us overwrite one of our own files.
static NSString *const kPidName = @"display-off-kbd.pid";
static NSString *const kKeepAwakeName = @"display-off-kbd.keepawake";
static NSString *const kLogName = @"display-off-kbd.log";
static const off_t kLogMaxBytes = 256 * 1024;

/// <per-user temp dir>/DeskLux, created with mode 0700 and owned by this user, or nil (then no
/// state or log file is written at all).
static NSString *privateStateDir(void) {
    static NSString *dir = nil;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        char buf[PATH_MAX];
        size_t n = confstr(_CS_DARWIN_USER_TEMP_DIR, buf, sizeof(buf));
        NSString *base = (n > 0 && n <= sizeof(buf)) ? [NSString stringWithUTF8String:buf] : nil;
        if (base.length == 0) base = NSTemporaryDirectory();
        if (base.length == 0) return;
        NSString *candidate = [base stringByAppendingPathComponent:@"DeskLux"];
        const char *path = candidate.fileSystemRepresentation;
        if (mkdir(path, 0700) != 0 && errno != EEXIST) return;
        struct stat st;
        if (lstat(path, &st) != 0 || !S_ISDIR(st.st_mode) || st.st_uid != getuid()) return;
        if ((st.st_mode & 077) != 0 && chmod(path, 0700) != 0) return;
        dir = candidate;
    });
    return dir;
}

/// Opens a file in the private state directory without following a symlink. Only a regular file
/// owned by this user with a single link is accepted; new files get mode 0600.
static int openStateFile(NSString *name, int flags) {
    NSString *dir = privateStateDir();
    if (!dir) return -1;
    NSString *path = [dir stringByAppendingPathComponent:name];
    int fd = open(path.fileSystemRepresentation, flags | O_NOFOLLOW | O_CLOEXEC, 0600);
    if (fd < 0) return -1;
    struct stat st;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_uid != getuid() || st.st_nlink != 1) {
        close(fd);
        return -1;
    }
    return fd;
}

static pid_t readPidFile(NSString *name) {
    int fd = openStateFile(name, O_RDONLY);
    if (fd < 0) return 0;
    char buf[32];
    ssize_t n = read(fd, buf, sizeof(buf) - 1);
    close(fd);
    if (n <= 0) return 0;
    buf[n] = '\0';
    char *end = NULL;
    long v = strtol(buf, &end, 10);
    if (end == buf || v <= 1 || v > INT_MAX) return 0;
    return (pid_t)v;
}

static void writePidFile(NSString *name) {
    int fd = openStateFile(name, O_WRONLY | O_CREAT | O_TRUNC);
    if (fd < 0) return;
    char buf[32];
    int len = snprintf(buf, sizeof(buf), "%d\n", (int)getpid());
    if (len > 0 && write(fd, buf, (size_t)len) < 0) {
        // Best effort: without a pid file the next run cannot replace this guard, nothing worse.
    }
    close(fd);
}

static void removeStateFile(NSString *name) {
    NSString *dir = privateStateDir();
    if (!dir) return;
    unlink([dir stringByAppendingPathComponent:name].fileSystemRepresentation);
}

/// The log, appended to (or emptied with `truncate`); it starts over once it passes kLogMaxBytes.
static FILE *openLogFile(BOOL truncate) {
    int fd = openStateFile(kLogName, O_WRONLY | O_CREAT | O_APPEND);
    if (fd < 0) return NULL;
    struct stat st;
    if (truncate || (fstat(fd, &st) == 0 && st.st_size > kLogMaxBytes)) {
        if (ftruncate(fd, 0) != 0) {
            close(fd);
            return NULL;
        }
    }
    FILE *fp = fdopen(fd, "a");
    if (!fp) close(fd);
    return fp;
}

/// True only for another running display-off-kbd. A stale pid file (guard killed, PID reused) or
/// one written by someone else must never make us signal an unrelated process.
static BOOL pidIsDisplayOffKbd(pid_t pid) {
    if (pid <= 1 || pid == getpid()) return NO;
    char path[PROC_PIDPATHINFO_MAXSIZE];
    char selfPath[PROC_PIDPATHINFO_MAXSIZE];
    if (proc_pidpath(pid, path, (uint32_t)sizeof(path)) <= 0) return NO;
    if (proc_pidpath(getpid(), selfPath, (uint32_t)sizeof(selfPath)) <= 0) return NO;
    const char *a = strrchr(path, '/');
    const char *b = strrchr(selfPath, '/');
    return strcmp(a ? a + 1 : path, b ? b + 1 : selfPath) == 0;
}

typedef NS_ENUM(NSInteger, WakeAssertionKind) {
    WakeKindNone = 0,
    WakeKindKeyboard = 1,
    WakeKindPointerOrTrackpad = 2,
    WakeKindSynthetic = 3,
    WakeKindUnknown = 4,
};

@interface TickleSnapshot : NSObject
@property (nonatomic, copy) NSString *assertName;
@property (nonatomic, copy) NSString *processName;
@property (nonatomic, assign) CFAbsoluteTime updateTime;
@property (nonatomic, assign) uint32_t assertionId;
@property (nonatomic, assign) WakeAssertionKind kind;
@end

@implementation TickleSnapshot
@end

static FILE *gLogFP = NULL;
static BOOL gActive = NO;
static BOOL gDryRun = NO;
static BOOL gKeepAwake = NO;
static IOPMAssertionID gKeepAwakeAssertion = kIOPMNullAssertionID;
static BOOL gWokenByKeyboard = NO;
static BOOL gDisplaysEnteredSleep = NO;
static CFAbsoluteTime gStartTime = 0;
static CFAbsoluteTime gLastSleepRequest = 0;
static CFAbsoluteTime gLastScreensDidSleep = 0;
static CFAbsoluteTime gLastKeyboardEvent = 0;
static CFAbsoluteTime gWakeVerifyUntil = 0;

static CFAbsoluteTime gBaselineTickleTime = 0;
static NSString *gBaselineTickleName = nil;
static uint32_t gBaselineAssertionId = 0;

static IOHIDManagerRef gPtrHidManager = NULL;
static IOHIDManagerRef gKbdHidManager = NULL;
static NSMutableArray *gSeizedDevices = nil;
static NSMutableArray *gKeyboardDevices = nil;
static NSMutableSet<NSString *> *gMouseVidPids = nil;
static NSMutableSet<NSString *> *gMouseOnlyProducts = nil;
static NSMutableArray<NSNumber *> *gUnknownWakeTimes = nil;

static CFMachPortRef gEventTap = NULL;
static CFRunLoopSourceRef gEventTapSource = NULL;

static void logMsg(NSString *fmt, ...) NS_FORMAT_FUNCTION(1, 2);
static void logMsg(NSString *fmt, ...) {
    va_list args;
    va_start(args, fmt);
    NSString *msg = [[NSString alloc] initWithFormat:fmt arguments:args];
    va_end(args);

    static NSDateFormatter *df = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        df = [[NSDateFormatter alloc] init];
        df.dateFormat = @"yyyy-MM-dd HH:mm:ss.SSS";
    });
    NSString *ts = nil;
    @synchronized(df) {
        ts = [df stringFromDate:[NSDate date]];
    }
    NSString *line = [NSString stringWithFormat:@"[%@] %@\n", ts, msg];

    if (gLogFP) {
        fputs(line.UTF8String, gLogFP);
        fflush(gLogFP);
    }
    fputs(line.UTF8String, stderr);
    fflush(stderr);
}

// Device names, USB vendor/product IDs and the product or process names inside WindowServer
// assertions stay out of the log unless --log-devices or DESKLUX_LOG_VERBOSE=1 is given.
static BOOL gLogDevices = NO;

static NSString *logDev(NSString *name) {
    return gLogDevices ? (name ?: @"") : @"<device>";
}

static NSString *logUsbIds(long vid, long pid) {
    return gLogDevices ? [NSString stringWithFormat:@" vid=0x%lx pid=0x%lx", vid, pid] : @"";
}

static id logDevSet(NSSet<NSString *> *names) {
    if (gLogDevices) return names ?: [NSSet set];
    return [NSString stringWithFormat:@"<%lu device(s)>", (unsigned long)names.count];
}

static NSString *logAssertName(NSString *name) {
    if (gLogDevices || name.length == 0) return name ?: @"";
    static NSRegularExpression *re = nil;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        re = [NSRegularExpression regularExpressionWithPattern:@"\\b(product|process):.*?(?=\\s\\w+:|$)"
                                                       options:0
                                                         error:nil];
    });
    if (!re) return @"<assertion>";
    return [re stringByReplacingMatchesInString:name options:0 range:NSMakeRange(0, name.length) withTemplate:@"$1:<device>"];
}

static NSString *hidStringProp(IOHIDDeviceRef dev, CFStringRef key) {
    if (!dev) return @"";
    CFTypeRef ref = IOHIDDeviceGetProperty(dev, key);
    if (ref && CFGetTypeID(ref) == CFStringGetTypeID()) {
        return (__bridge NSString *)ref;
    }
    return @"";
}

static long hidIntProp(IOHIDDeviceRef dev, CFStringRef key) {
    if (!dev) return 0;
    CFTypeRef ref = IOHIDDeviceGetProperty(dev, key);
    if (ref && CFGetTypeID(ref) == CFNumberGetTypeID()) {
        long v = 0;
        CFNumberGetValue((CFNumberRef)ref, kCFNumberLongType, &v);
        return v;
    }
    return 0;
}

static BOOL hidBoolProp(IOHIDDeviceRef dev, CFStringRef key) {
    if (!dev) return NO;
    CFTypeRef ref = IOHIDDeviceGetProperty(dev, key);
    if (ref && CFGetTypeID(ref) == CFBooleanGetTypeID()) {
        return CFBooleanGetValue((CFBooleanRef)ref);
    }
    if (ref && CFGetTypeID(ref) == CFNumberGetTypeID()) {
        long v = 0;
        CFNumberGetValue((CFNumberRef)ref, kCFNumberLongType, &v);
        return v != 0;
    }
    return NO;
}

static BOOL allDisplaysAsleep(void) {
    CGDirectDisplayID displays[16];
    uint32_t count = 0;
    if (CGGetOnlineDisplayList(16, displays, &count) != kCGErrorSuccess || count == 0) {
        return CGDisplayIsAsleep(CGMainDisplayID()) != 0;
    }
    for (uint32_t i = 0; i < count; i++) {
        if (!CGDisplayIsAsleep(displays[i])) {
            return NO;
        }
    }
    return YES;
}

static NSString *displayStatesSummary(void) {
    CGDirectDisplayID displays[16];
    uint32_t count = 0;
    NSMutableArray *parts = [NSMutableArray array];
    if (CGGetOnlineDisplayList(16, displays, &count) == kCGErrorSuccess) {
        for (uint32_t i = 0; i < count; i++) {
            [parts addObject:[NSString stringWithFormat:@"id=%u(%s):%s",
                              displays[i],
                              CGDisplayIsBuiltin(displays[i]) ? "builtin" : "external",
                              CGDisplayIsAsleep(displays[i]) ? "asleep" : "awake"]];
        }
    }
    return [parts componentsJoinedByString:@", "];
}

static BOOL parseTickleEventType(NSString *assertName, long *outEventType) {
    if (!assertName) return NO;
    NSRange r = [assertName rangeOfString:@"eventType:"];
    if (r.location == NSNotFound) return NO;
    NSString *tail = [assertName substringFromIndex:(r.location + r.length)];
    const char *s = tail.UTF8String;
    if (!s || *s == '\0') return NO;
    char *endptr = NULL;
    long val = strtol(s, &endptr, 10);
    if (endptr == s) return NO;
    if (outEventType) *outEventType = val;
    return YES;
}

static NSString *extractTickleProduct(NSString *assertName) {
    if (!assertName) return @"";
    NSRange pRange = [assertName rangeOfString:@"product:"];
    if (pRange.location == NSNotFound) return @"";
    NSUInteger start = pRange.location + pRange.length;
    NSRange rest = NSMakeRange(start, assertName.length - start);
    NSRange eRange = [assertName rangeOfString:@" eventType:" options:0 range:rest];
    NSString *raw = (eRange.location != NSNotFound)
        ? [assertName substringWithRange:NSMakeRange(start, eRange.location - start)]
        : [assertName substringFromIndex:start];
    return [raw stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
}

static const char *wakeKindName(WakeAssertionKind kind) {
    switch (kind) {
        case WakeKindNone: return "none";
        case WakeKindKeyboard: return "keyboard";
        case WakeKindPointerOrTrackpad: return "pointer/trackpad";
        case WakeKindSynthetic: return "synthetic";
        case WakeKindUnknown: return "unknown";
    }
    return "unknown";
}

static WakeAssertionKind classifyTickleName(NSString *assertName, NSSet<NSString *> *mouseOnlyProducts) {
    if (!assertName || assertName.length == 0) {
        return WakeKindNone;
    }

    if ([assertName isEqualToString:@"display-off-kbd wake"]) {
        return WakeKindKeyboard;
    }

    if ([assertName containsString:@"tickle.nxevent"]) {
        return WakeKindSynthetic;
    }

    // Touch ID sensor on Lock Screen (AppleMesaShim)
    if ([assertName containsString:@"service:AppleMesaShim"]) {
        return WakeKindKeyboard;
    }

    // Built-in MacBook multitouch trackpad
    if ([assertName containsString:@"service:AppleMultitouchDevice"]) {
        return WakeKindPointerOrTrackpad;
    }

    long eventType = -1;
    if (parseTickleEventType(assertName, &eventType)) {
        // IOHIDEventTypes:
        //   2  = Button (mouse click)
        //   3  = Keyboard (keyboards + hardware buttons like AppleM68Buttons)
        //   6  = Scroll
        //   11 = Digitizer (trackpad multitouch)
        //   17 = Pointer (mouse movement)
        if (eventType == 3) {
            NSString *prod = extractTickleProduct(assertName);
            if (prod.length > 0 && mouseOnlyProducts && [mouseOnlyProducts containsObject:prod]) {
                return WakeKindPointerOrTrackpad;
            }
            return WakeKindKeyboard;
        }
        if (eventType == 17 || eventType == 11 || eventType == 6 || eventType == 2) {
            return WakeKindPointerOrTrackpad;
        }
    }

    return WakeKindUnknown;
}

static TickleSnapshot *readCurrentWindowServerTickle(void) {
    CFDictionaryRef rawDict = NULL;
    IOReturn rc = IOPMCopyAssertionsByProcess(&rawDict);
    if (rc != kIOReturnSuccess || !rawDict) {
        return nil;
    }
    NSDictionary *byProc = CFBridgingRelease(rawDict);

    TickleSnapshot *best = nil;
    for (id pidKey in byProc) {
        id listObj = byProc[pidKey];
        if (![listObj isKindOfClass:[NSArray class]]) continue;
        for (id itemObj in (NSArray *)listObj) {
            if (![itemObj isKindOfClass:[NSDictionary class]]) continue;
            NSDictionary *a = (NSDictionary *)itemObj;
            NSString *atype = a[@"AssertType"];
            NSString *trueType = a[@"AssertionTrueType"];
            BOOL isUserActive = ([atype isKindOfClass:[NSString class]] && [atype isEqualToString:@"UserIsActive"])
                             || ([trueType isKindOfClass:[NSString class]] && [trueType isEqualToString:@"UserIsActive"]);
            if (!isUserActive) continue;

            NSString *aname = [a[@"AssertName"] isKindOfClass:[NSString class]] ? a[@"AssertName"] : @"";
            NSString *procName = [a[@"Process Name"] isKindOfClass:[NSString class]] ? a[@"Process Name"] : @"";

            BOOL isWS = [procName isEqualToString:@"WindowServer"]
                     || [aname hasPrefix:@"com.apple.iohideventsystem.queue.tickle"]
                     || [aname isEqualToString:@"display-off-kbd wake"];
            if (!isWS) continue;

            NSDate *upd = [a[@"AssertTimeoutUpdateTime"] isKindOfClass:[NSDate class]]
                ? a[@"AssertTimeoutUpdateTime"]
                : ([a[@"AssertStartWhen"] isKindOfClass:[NSDate class]] ? a[@"AssertStartWhen"] : nil);
            CFAbsoluteTime ts = upd ? [upd timeIntervalSinceReferenceDate] : 0;
            uint32_t aid = [a[@"AssertionId"] isKindOfClass:[NSNumber class]] ? [a[@"AssertionId"] unsignedIntValue] : 0;

            if (!best || ts >= best.updateTime) {
                TickleSnapshot *snap = [[TickleSnapshot alloc] init];
                snap.assertName = aname;
                snap.processName = procName;
                snap.updateTime = ts;
                snap.assertionId = aid;
                snap.kind = classifyTickleName(aname, gMouseOnlyProducts);
                best = snap;
            }
        }
    }
    return best;
}

static void recordBaselineTickle(TickleSnapshot *snap, NSString *reason) {
    if (!snap) return;
    gBaselineTickleTime = snap.updateTime;
    gBaselineTickleName = [snap.assertName copy];
    gBaselineAssertionId = snap.assertionId;
    if (reason) {
        logMsg(@"Baseline UserIsActive (%@): kind=%s id=%u ts=%.0f name=\"%@\"",
               reason, wakeKindName(snap.kind), snap.assertionId, snap.updateTime, logAssertName(snap.assertName));
    }
}

static BOOL isFreshKeyboardTickle(TickleSnapshot *snap,
                                  CFAbsoluteTime now,
                                  CFAbsoluteTime startTime,
                                  BOOL displaysEnteredSleep,
                                  CFAbsoluteTime baselineTime,
                                  NSString *baselineName,
                                  uint32_t baselineId) {
    if (!snap || snap.kind != WakeKindKeyboard) {
        return NO;
    }

    if ([snap.assertName isEqualToString:@"display-off-kbd wake"]) {
        return YES;
    }

    // Ignore launch-time Enter key grace window
    if (now - startTime < 0.60) {
        return NO;
    }

    // Must be recent (within 4 seconds; AssertTimeoutUpdateTime has 1s granularity)
    if (snap.updateTime <= 0 || fabs(now - snap.updateTime) > 4.0) {
        return NO;
    }

    BOOL changedFromBaseline = (snap.updateTime > baselineTime)
                            || (baselineName == nil)
                            || ![snap.assertName isEqualToString:baselineName]
                            || (snap.assertionId != baselineId);
    if (changedFromBaseline) {
        return YES;
    }

    // After initial sleep has settled (>3s since launch), any fresh <=4s keyboard tickle is real
    if (displaysEnteredSleep && (now - startTime >= 3.0)) {
        return YES;
    }

    return NO;
}

static void runPmsetDisplaySleepNow(void) {
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    if (now - gLastSleepRequest < 1.2) {
        return;
    }
    gLastSleepRequest = now;
    pid_t pid = 0;
    char *argv[] = { "/usr/bin/pmset", "displaysleepnow", NULL };
    int rc = posix_spawn(&pid, "/usr/bin/pmset", NULL, NULL, argv, environ);
    logMsg(@"Triggered pmset displaysleepnow (spawn rc=%d pid=%d)", rc, (int)pid);
}

static BOOL acquireKeepAwakeAssertion(void) {
    if (gKeepAwakeAssertion != kIOPMNullAssertionID) {
        return YES;
    }
    IOPMAssertionID aid = kIOPMNullAssertionID;
    IOReturn rc = IOPMAssertionCreateWithName(
        kIOPMAssertionTypePreventUserIdleSystemSleep,
        kIOPMAssertionLevelOn,
        CFSTR("DeskLux Displays-Off Keep Machine Awake"),
        &aid
    );
    if (rc == kIOReturnSuccess && aid != kIOPMNullAssertionID) {
        gKeepAwakeAssertion = aid;
        writePidFile(kKeepAwakeName);
        logMsg(@"Acquired PreventUserIdleSystemSleep assertion (id=%u) — machine stays awake while displays sleep", aid);
        return YES;
    }
    logMsg(@"WARNING: Failed to acquire PreventUserIdleSystemSleep assertion (rc=0x%x)", rc);
    return NO;
}

static void releaseKeepAwakeAssertion(void) {
    if (gKeepAwakeAssertion != kIOPMNullAssertionID) {
        IOPMAssertionID aid = gKeepAwakeAssertion;
        gKeepAwakeAssertion = kIOPMNullAssertionID;
        IOReturn rc = IOPMAssertionRelease(aid);
        logMsg(@"Released PreventUserIdleSystemSleep assertion (id=%u, rc=0x%x)", aid, rc);
    }
    if (readPidFile(kKeepAwakeName) == getpid()) {
        removeStateFile(kKeepAwakeName);
    }
}

static void wakeDisplaysNow(void) {
    IOPMAssertionID aid = 0;
    IOReturn rc = IOPMAssertionDeclareUserActivity(
        CFSTR("display-off-kbd wake"),
        kIOPMUserActiveLocal,
        &aid
    );
    logMsg(@"Declared UserIsActive wake assertion (rc=0x%x id=%u)", rc, aid);
    pid_t pid = 0;
    // Hold UserIsActive for 2s in child process so external OLED (PG32UCDP) finishes DP/USB-C link training
    char *argv[] = { "/usr/bin/caffeinate", "-u", "-t", "2", NULL };
    posix_spawn(&pid, "/usr/bin/caffeinate", NULL, NULL, argv, environ);
}

static void releaseAllAndExit(BOOL wake, NSString *reason) {
    if (!gActive && reason) {
        logMsg(@"Shutdown (%@)", reason);
    }
    gActive = NO;

    if (gEventTap) {
        CGEventTapEnable(gEventTap, false);
        if (gEventTapSource) {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), gEventTapSource, kCFRunLoopCommonModes);
            CFRelease(gEventTapSource);
            gEventTapSource = NULL;
        }
        CFRelease(gEventTap);
        gEventTap = NULL;
    }

    for (id obj in gSeizedDevices) {
        IOHIDDeviceRef dev = (__bridge IOHIDDeviceRef)obj;
        IOHIDDeviceClose(dev, kIOHIDOptionsTypeNone);
    }
    [gSeizedDevices removeAllObjects];

    if (gPtrHidManager) {
        IOHIDManagerUnscheduleFromRunLoop(gPtrHidManager, CFRunLoopGetMain(), kCFRunLoopCommonModes);
        IOHIDManagerClose(gPtrHidManager, kIOHIDOptionsTypeNone);
        CFRelease(gPtrHidManager);
        gPtrHidManager = NULL;
    }

    [gKeyboardDevices removeAllObjects];
    if (gKbdHidManager) {
        IOHIDManagerUnscheduleFromRunLoop(gKbdHidManager, CFRunLoopGetMain(), kCFRunLoopCommonModes);
        IOHIDManagerClose(gKbdHidManager, kIOHIDOptionsTypeNone);
        CFRelease(gKbdHidManager);
        gKbdHidManager = NULL;
    }

    releaseKeepAwakeAssertion();

    // Remove PID file only if it still points to us
    if (readPidFile(kPidName) == getpid()) {
        removeStateFile(kPidName);
    }

    logMsg(@"Released all seized pointer devices (%@). Displays: %@", reason ?: @"done", displayStatesSummary());

    if (wake) {
        wakeDisplaysNow();
    }

    if (gLogFP) {
        fclose(gLogFP);
        gLogFP = NULL;
    }
    _exit(0);
}

static void triggerKeyboardWake(NSString *sourceDesc) {
    if (!gActive || gWokenByKeyboard) return;
    gWokenByKeyboard = YES;
    gLastKeyboardEvent = CFAbsoluteTimeGetCurrent();
    logMsg(@"Keyboard wake triggered by: %@", sourceDesc);
    dispatch_async(dispatch_get_main_queue(), ^{
        releaseAllAndExit(YES, sourceDesc);
    });
}

static BOOL checkPowerAssertionForKeyboardWake(NSString *context) {
    if (!gActive || gWokenByKeyboard) return YES;
    TickleSnapshot *snap = readCurrentWindowServerTickle();
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    if (isFreshKeyboardTickle(snap, now, gStartTime, gDisplaysEnteredSleep,
                              gBaselineTickleTime, gBaselineTickleName, gBaselineAssertionId)) {
        triggerKeyboardWake([NSString stringWithFormat:@"PowerAssertion(%@): %@", context, logAssertName(snap.assertName)]);
        return YES;
    }
    return NO;
}

static void hidKeyboardCallback(void *ctx, IOReturn result, void *sender, IOHIDValueRef value) {
    (void)ctx;
    (void)result;
    if (!gActive || gWokenByKeyboard) return;

    // Grace window right after launch so releasing the invoking Enter key doesn't immediately wake
    if (CFAbsoluteTimeGetCurrent() - gStartTime < 0.60) return;

    IOHIDElementRef elem = IOHIDValueGetElement(value);
    if (!elem) return;

    IOHIDDeviceRef dev = IOHIDElementGetDevice(elem);
    if (!dev && sender) {
        dev = (IOHIDDeviceRef)sender;
    }

    if (dev) {
        BOOL builtIn = hidBoolProp(dev, CFSTR(kIOHIDBuiltInKey));
        long vid = hidIntProp(dev, CFSTR(kIOHIDVendorIDKey));
        long pid = hidIntProp(dev, CFSTR(kIOHIDProductIDKey));
        NSString *vp = [NSString stringWithFormat:@"%ld:%ld", vid, pid];
        if (!builtIn && vid != 0 && pid != 0 && [gMouseVidPids containsObject:vp]) {
            return;
        }
    }

    IOHIDElementType etype = IOHIDElementGetType(elem);
    if (etype != kIOHIDElementTypeInput_Button && etype != kIOHIDElementTypeInput_Misc) return;

    uint32_t usagePage = IOHIDElementGetUsagePage(elem);
    uint32_t usage = IOHIDElementGetUsage(elem);
    CFIndex intVal = IOHIDValueGetIntegerValue(value);

    // Trigger only on key-down (val == 1) of real keyboard keys (0x07: 0x04..0xE7) or Apple Fn/Globe (0xFF: 0x03)
    BOOL isRealKey = (usagePage == kHIDPage_KeyboardOrKeypad && usage >= 0x04 && usage <= 0xE7)
                  || (usagePage == 0x00FF && usage == 0x03);

    if (isRealKey && intVal == 1) {
        // Which key woke the displays is not logged.
        triggerKeyboardWake(@"IOHID keyboard key-down");
    }
}

static void pointerDeviceMatched(void *ctx, IOReturn result, void *sender, IOHIDDeviceRef dev) {
    (void)ctx; (void)result; (void)sender;
    if (!dev) return;

    long primaryUP = hidIntProp(dev, CFSTR(kIOHIDPrimaryUsagePageKey));
    long primaryU  = hidIntProp(dev, CFSTR(kIOHIDPrimaryUsageKey));
    if (primaryUP != kHIDPage_GenericDesktop || primaryU != kHIDUsage_GD_Mouse) {
        return;
    }

    NSString *prod = hidStringProp(dev, CFSTR(kIOHIDProductKey));
    NSString *trans = hidStringProp(dev, CFSTR(kIOHIDTransportKey));
    long vid = hidIntProp(dev, CFSTR(kIOHIDVendorIDKey));
    long pid = hidIntProp(dev, CFSTR(kIOHIDProductIDKey));
    BOOL builtIn = hidBoolProp(dev, CFSTR(kIOHIDBuiltInKey));

    if (!builtIn && vid != 0 && pid != 0) {
        [gMouseVidPids addObject:[NSString stringWithFormat:@"%ld:%ld", vid, pid]];
        if (prod.length > 0) {
            [gMouseOnlyProducts addObject:prod];
        }
    }

    IOReturn rc = IOHIDDeviceOpen(dev, kIOHIDOptionsTypeSeizeDevice);
    logMsg(@"SEIZE pointer: '%@' (trans=%@ builtIn=%d%@) -> rc=0x%x",
           logDev(prod), trans, builtIn, logUsbIds(vid, pid), rc);
    if (rc == kIOReturnSuccess) {
        if (gDryRun) {
            IOHIDDeviceClose(dev, kIOHIDOptionsTypeNone);
        } else {
            id obj = (__bridge id)dev;
            if (![gSeizedDevices containsObject:obj]) {
                [gSeizedDevices addObject:obj];
            }
        }
    }
}

static void pointerDeviceRemoved(void *ctx, IOReturn result, void *sender, IOHIDDeviceRef dev) {
    (void)ctx; (void)result; (void)sender;
    if (!dev) return;
    id obj = (__bridge id)dev;
    if ([gSeizedDevices containsObject:obj]) {
        [gSeizedDevices removeObject:obj];
        logMsg(@"Pointer device disconnected: '%@'", logDev(hidStringProp(dev, CFSTR(kIOHIDProductKey))));
    }
}

static void keyboardDeviceMatched(void *ctx, IOReturn result, void *sender, IOHIDDeviceRef dev) {
    (void)ctx; (void)result; (void)sender;
    if (!dev) return;

    long primaryUP = hidIntProp(dev, CFSTR(kIOHIDPrimaryUsagePageKey));
    long primaryU  = hidIntProp(dev, CFSTR(kIOHIDPrimaryUsageKey));
    if (primaryUP != kHIDPage_GenericDesktop || primaryU != kHIDUsage_GD_Keyboard) {
        return;
    }

    NSString *prod = hidStringProp(dev, CFSTR(kIOHIDProductKey));
    NSString *trans = hidStringProp(dev, CFSTR(kIOHIDTransportKey));
    long vid = hidIntProp(dev, CFSTR(kIOHIDVendorIDKey));
    long pid = hidIntProp(dev, CFSTR(kIOHIDProductIDKey));
    BOOL builtIn = hidBoolProp(dev, CFSTR(kIOHIDBuiltInKey));
    NSString *vp = [NSString stringWithFormat:@"%ld:%ld", vid, pid];

    if (!builtIn && vid != 0 && pid != 0 && [gMouseVidPids containsObject:vp]) {
        logMsg(@"SKIP mouse keyboard-macro endpoint: '%@'%@", logDev(prod), logUsbIds(vid, pid));
        return;
    }

    logMsg(@"WATCH keyboard: '%@' (trans=%@ builtIn=%d%@)",
           logDev(prod), trans, builtIn, logUsbIds(vid, pid));
    if (!gDryRun) {
        id obj = (__bridge id)dev;
        if (![gKeyboardDevices containsObject:obj]) {
            [gKeyboardDevices addObject:obj];
        }
    }
}

static void keyboardDeviceRemoved(void *ctx, IOReturn result, void *sender, IOHIDDeviceRef dev) {
    (void)ctx; (void)result; (void)sender;
    if (!dev) return;
    id obj = (__bridge id)dev;
    if ([gKeyboardDevices containsObject:obj]) {
        [gKeyboardDevices removeObject:obj];
        logMsg(@"Keyboard device disconnected (hotplug watcher remains armed): '%@'",
               logDev(hidStringProp(dev, CFSTR(kIOHIDProductKey))));
    }
}

static CGEventRef eventTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userInfo) {
    (void)proxy;
    (void)userInfo;

    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (gEventTap && gActive) {
            CGEventTapEnable(gEventTap, true);
        }
        return event;
    }

    if (!gActive) return event;

    if (type == kCGEventKeyDown || type == kCGEventFlagsChanged) {
        if (CFAbsoluteTimeGetCurrent() - gStartTime < 0.60) {
            return event;
        }
        triggerKeyboardWake(type == kCGEventKeyDown ? @"CGEventTap keyDown" : @"CGEventTap flagsChanged");
        // Swallow the waking keyDown so pressing Space/Enter doesn't type into focused app;
        // let flagsChanged pass through so modifiers don't stick.
        return (type == kCGEventKeyDown) ? NULL : event;
    }

    // Swallow any leaked pointer/trackpad/scroll events while display-off guard is active
    return NULL;
}

static void setupHidManagers(BOOL dryRun) {
    gDryRun = dryRun;

    // 1. Pointer manager (UsagePage=1 Generic Desktop, Usage=2 Mouse) — runs first to populate gMouseVidPids / gMouseOnlyProducts
    gPtrHidManager = IOHIDManagerCreate(kCFAllocatorDefault, kIOHIDOptionsTypeNone);
    NSDictionary *ptrMatch = @{
        @(kIOHIDPrimaryUsagePageKey): @(kHIDPage_GenericDesktop),
        @(kIOHIDPrimaryUsageKey): @(kHIDUsage_GD_Mouse),
    };
    IOHIDManagerSetDeviceMatching(gPtrHidManager, (__bridge CFDictionaryRef)ptrMatch);
    IOHIDManagerRegisterDeviceMatchingCallback(gPtrHidManager, pointerDeviceMatched, NULL);
    IOHIDManagerRegisterDeviceRemovalCallback(gPtrHidManager, pointerDeviceRemoved, NULL);
    IOHIDManagerScheduleWithRunLoop(gPtrHidManager, CFRunLoopGetMain(), kCFRunLoopCommonModes);
    IOReturn ptrRc = IOHIDManagerOpen(gPtrHidManager, kIOHIDOptionsTypeNone);
    if (ptrRc != kIOReturnSuccess) {
        logMsg(@"WARNING: Pointer IOHIDManagerOpen returned 0x%x", ptrRc);
    }

    // Pump runloop briefly so initial pointer matching callbacks populate gMouseVidPids before keyboard matching
    CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.05, false);

    // 2. Keyboard manager (UsagePage=1 Generic Desktop, Usage=6 Keyboard) — supports hotplug + runloop input callbacks
    gKbdHidManager = IOHIDManagerCreate(kCFAllocatorDefault, kIOHIDOptionsTypeNone);
    NSDictionary *kbdMatch = @{
        @(kIOHIDPrimaryUsagePageKey): @(kHIDPage_GenericDesktop),
        @(kIOHIDPrimaryUsageKey): @(kHIDUsage_GD_Keyboard),
    };
    IOHIDManagerSetDeviceMatching(gKbdHidManager, (__bridge CFDictionaryRef)kbdMatch);
    IOHIDManagerRegisterDeviceMatchingCallback(gKbdHidManager, keyboardDeviceMatched, NULL);
    IOHIDManagerRegisterDeviceRemovalCallback(gKbdHidManager, keyboardDeviceRemoved, NULL);
    if (!dryRun) {
        IOHIDManagerRegisterInputValueCallback(gKbdHidManager, hidKeyboardCallback, NULL);
    }
    IOHIDManagerScheduleWithRunLoop(gKbdHidManager, CFRunLoopGetMain(), kCFRunLoopCommonModes);
    IOReturn kbdRc = IOHIDManagerOpen(gKbdHidManager, kIOHIDOptionsTypeNone);
    if (kbdRc != kIOReturnSuccess) {
        logMsg(@"WARNING: Keyboard IOHIDManagerOpen returned 0x%x", kbdRc);
    }

    CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.05, false);
}

@interface DisplayWatcher : NSObject
@end

@implementation DisplayWatcher
- (void)onScreensDidSleep:(NSNotification *)note {
    (void)note;
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    gDisplaysEnteredSleep = YES;
    gLastScreensDidSleep = now;
    logMsg(@"NSWorkspace: screensDidSleep (%@)", displayStatesSummary());
    // Capture initial sleep baseline right after startup so launch Enter key isn't mistaken for wake
    if (now - gStartTime < 2.5) {
        TickleSnapshot *snap = readCurrentWindowServerTickle();
        if (snap) {
            recordBaselineTickle(snap, @"initial-sleep");
        }
    }
}

- (void)onScreenDidUnlock:(NSNotification *)note {
    (void)note;
    if (!gActive || gWokenByKeyboard) return;
    triggerKeyboardWake(@"NSDistributedNotification: com.apple.screenIsUnlocked");
}

- (void)onScreensDidWake:(NSNotification *)note {
    (void)note;
    if (!gActive || gWokenByKeyboard) return;

    // Step 1 (0ms): Immediately inspect WindowServer's UserIsActive assertion!
    // This works even under Lock Screen / Secure Input and when WindowServer swallows the waking keystroke.
    if (checkPowerAssertionForKeyboardWake(@"screensDidWake-0ms")) {
        return;
    }

    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    TickleSnapshot *snap = readCurrentWindowServerTickle();
    if (snap && (snap.kind == WakeKindPointerOrTrackpad || snap.kind == WakeKindSynthetic)) {
        recordBaselineTickle(snap, @"suppressed-wake");
    }

    logMsg(@"NSWorkspace: screensDidWake without keyboard yet (assertion kind=%s name=\"%@\") — verifying in 120ms (%@)",
           snap ? wakeKindName(snap.kind) : "none",
           snap ? logAssertName(snap.assertName) : @"",
           displayStatesSummary());

    gWakeVerifyUntil = now + 0.30;

    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(120 * NSEC_PER_MSEC)), dispatch_get_main_queue(), ^{
        if (!gActive || gWokenByKeyboard) return;
        if (CFAbsoluteTimeGetCurrent() - gLastKeyboardEvent < 1.0) return;

        // Re-check WindowServer assertion after 120ms settle
        if (checkPowerAssertionForKeyboardWake(@"screensDidWake-120ms")) {
            return;
        }

        if (allDisplaysAsleep()) return;

        TickleSnapshot *snap2 = readCurrentWindowServerTickle();
        if (snap2 && (snap2.kind == WakeKindPointerOrTrackpad || snap2.kind == WakeKindSynthetic)) {
            recordBaselineTickle(snap2, @"suppressed-wake-120ms");
            logMsg(@"Non-keyboard display wake (%s: \"%@\") intercepted — re-sleeping displays!",
                   wakeKindName(snap2.kind), logAssertName(snap2.assertName));
            runPmsetDisplaySleepNow();
            return;
        }

        // Fail-open circuit breaker ONLY for unrecognized wake sources (never trips on mouse/trackpad/nxevent)
        CFAbsoluteTime tNow = CFAbsoluteTimeGetCurrent();
        [gUnknownWakeTimes addObject:@(tNow)];
        while (gUnknownWakeTimes.count > 0 && (tNow - gUnknownWakeTimes.firstObject.doubleValue) > 8.0) {
            [gUnknownWakeTimes removeObjectAtIndex:0];
        }
        if (gUnknownWakeTimes.count >= 3) {
            logMsg(@"FAIL-OPEN: %lu unrecognized display wakes in 8s (last=\"%@\") — releasing guard to prevent lockout!",
                   (unsigned long)gUnknownWakeTimes.count, snap2 ? logAssertName(snap2.assertName) : @"");
            triggerKeyboardWake(@"fail-open unrecognized wakes");
            return;
        }

        logMsg(@"Unrecognized non-keyboard wake (%lu/3 in 8s, last=\"%@\") — re-sleeping displays!",
               (unsigned long)gUnknownWakeTimes.count, snap2 ? logAssertName(snap2.assertName) : @"");
        runPmsetDisplaySleepNow();
    });
}
@end

static dispatch_source_t installSignalSource(int sig, BOOL wakeOnExit) {
    signal(sig, SIG_IGN);
    dispatch_source_t src = dispatch_source_create(DISPATCH_SOURCE_TYPE_SIGNAL, (uintptr_t)sig, 0, dispatch_get_main_queue());
    dispatch_source_set_event_handler(src, ^{
        logMsg(@"Received signal %d — releasing pointers (wake=%d)", sig, wakeOnExit);
        releaseAllAndExit(wakeOnExit, [NSString stringWithFormat:@"signal %d", sig]);
    });
    dispatch_resume(src);
    return src;
}

static void stopExistingInstance(BOOL wake) {
    pid_t oldPid = readPidFile(kPidName);
    if (oldPid > 0) {
        if (pidIsDisplayOffKbd(oldPid)) {
            kill(oldPid, wake ? SIGTERM : SIGUSR1);
            usleep(200000);
        } else if (oldPid != getpid()) {
            logMsg(@"Ignoring stale pid file: pid %d is not display-off-kbd", (int)oldPid);
        }
        removeStateFile(kPidName);
        removeStateFile(kKeepAwakeName);
    }
    if (wake) {
        wakeDisplaysNow();
    }
}

static int runSelfTest(void) {
    int failures = 0;
    NSSet<NSString *> *mice = [NSSet setWithArray:@[@"Keychron Ultra-Link 8K"]];

    struct {
        const char *name;
        WakeAssertionKind expected;
    } cases[] = {
        { "com.apple.iohideventsystem.queue.tickle serviceID:1000209e3 service:AppleUserHIDEventService product:Keychron Q12 HE eventType:3", WakeKindKeyboard },
        { "com.apple.iohideventsystem.queue.tickle serviceID:100000bd7 service:AppleHIDKeyboardEventDriverV2 product:Apple Internal Keyboard / Trackpad eventType:3", WakeKindKeyboard },
        { "com.apple.iohideventsystem.queue.tickle serviceID:10000031a service:AppleM68Buttons product:(null) eventType:3", WakeKindKeyboard },
        { "com.apple.iohideventsystem.queue.tickle serviceID:1000009da service:AppleMesaShim product:(null) eventType:29", WakeKindKeyboard },
        { "display-off-kbd wake", WakeKindKeyboard },
        { "com.apple.iohideventsystem.queue.tickle serviceID:10001c6e0 service:AppleUserHIDEventService product:Keychron Ultra-Link 8K eventType:17", WakeKindPointerOrTrackpad },
        { "com.apple.iohideventsystem.queue.tickle serviceID:10001c6d5 service:AppleUserHIDEventService product:Keychron Ultra-Link 8K eventType:3", WakeKindPointerOrTrackpad },
        { "com.apple.iohideventsystem.queue.tickle serviceID:100000bfe service:AppleMultitouchDevice product:Apple Internal Keyboard / Trackpad eventType:11", WakeKindPointerOrTrackpad },
        { "com.apple.iohideventsystem.queue.tickle.nxevent service:IOHIDSystem pid:9984 process:InstantSpaceSwitcher", WakeKindSynthetic },
        { "com.apple.iohideventsystem.queue.tickle serviceID:0 service:(null) product:(null) eventType:30", WakeKindUnknown },
    };

    size_t n = sizeof(cases) / sizeof(cases[0]);
    for (size_t i = 0; i < n; i++) {
        NSString *s = [NSString stringWithUTF8String:cases[i].name];
        WakeAssertionKind got = classifyTickleName(s, mice);
        BOOL ok = (got == cases[i].expected);
        printf("[%s] classify case %zu: got=%s expected=%s\n",
               ok ? "PASS" : "FAIL", i + 1, wakeKindName(got), wakeKindName(cases[i].expected));
        if (!ok) failures++;
    }

    // Freshness / baseline tests
    TickleSnapshot *kbdSnap = [[TickleSnapshot alloc] init];
    kbdSnap.assertName = @"com.apple.iohideventsystem.queue.tickle serviceID:1000209e3 service:AppleUserHIDEventService product:Keychron Q12 HE eventType:3";
    kbdSnap.kind = WakeKindKeyboard;
    kbdSnap.assertionId = 100;

    // Case A: Launch Enter key at t=100.0, checked at t=100.4 (inside grace) -> NO
    kbdSnap.updateTime = 100.0;
    BOOL cA = !isFreshKeyboardTickle(kbdSnap, 100.4, 100.0, YES, 100.0, kbdSnap.assertName, 100);
    printf("[%s] freshness case A (launch grace): %d\n", cA ? "PASS" : "FAIL", cA);
    if (!cA) failures++;

    // Case B: Launch Enter key at t=100.0, checked at t=101.2 (unchanged baseline, <3s) -> NO
    BOOL cB = !isFreshKeyboardTickle(kbdSnap, 101.2, 100.0, YES, 100.0, kbdSnap.assertName, 100);
    printf("[%s] freshness case B (stale launch baseline): %d\n", cB ? "PASS" : "FAIL", cB);
    if (!cB) failures++;

    // Case C: Real Spacebar 8h later on Lock Screen (t=28900.2, updateTime=28900.0) -> YES
    kbdSnap.updateTime = 28900.0;
    BOOL cC = isFreshKeyboardTickle(kbdSnap, 28900.2, 100.0, YES, 100.0, kbdSnap.assertName, 100);
    printf("[%s] freshness case C (8h later lock-screen Spacebar): %d\n", cC ? "PASS" : "FAIL", cC);
    if (!cC) failures++;

    // Case D: Same-second transition mouse(eventType:17) -> Spacebar(eventType:3) at t=200.5 -> YES
    kbdSnap.updateTime = 200.0;
    NSString *mouseName = @"com.apple.iohideventsystem.queue.tickle serviceID:10001c6e0 service:AppleUserHIDEventService product:Keychron Ultra-Link 8K eventType:17";
    BOOL cD = isFreshKeyboardTickle(kbdSnap, 200.5, 100.0, YES, 200.0, mouseName, 100);
    printf("[%s] freshness case D (same-second mouse->Spacebar): %d\n", cD ? "PASS" : "FAIL", cD);
    if (!cD) failures++;

    // Case E: Spurious non-HID wake 20s after old keypress -> NO
    kbdSnap.updateTime = 180.0;
    BOOL cE = !isFreshKeyboardTickle(kbdSnap, 200.5, 100.0, YES, 100.0, mouseName, 100);
    printf("[%s] freshness case E (stale 20s old assertion): %d\n", cE ? "PASS" : "FAIL", cE);
    if (!cE) failures++;

    // Device names stay out of the default log
    BOOL savedLogDevices = gLogDevices;
    gLogDevices = NO;
    NSString *hidden = logAssertName(@"com.apple.iohideventsystem.queue.tickle serviceID:1000209e3 service:AppleUserHIDEventService product:Keychron Q12 HE eventType:3");
    NSString *hiddenProc = logAssertName(@"com.apple.iohideventsystem.queue.tickle.nxevent service:IOHIDSystem pid:9984 process:InstantSpaceSwitcher");
    BOOL redactOk = [hidden rangeOfString:@"Keychron"].location == NSNotFound
                 && [hidden hasSuffix:@"product:<device> eventType:3"]
                 && [hiddenProc hasSuffix:@"process:<device>"]
                 && [logDev(@"Keychron Q12 HE") isEqualToString:@"<device>"]
                 && logUsbIds(0x3434, 0x0d10).length == 0;
    gLogDevices = savedLogDevices;
    printf("[%s] device names and USB IDs are redacted in the log\n", redactOk ? "PASS" : "FAIL");
    if (!redactOk) failures++;

    // Private state directory and pid checks
    NSString *dir = privateStateDir();
    struct stat dst;
    BOOL dirOk = dir && lstat(dir.fileSystemRepresentation, &dst) == 0 && S_ISDIR(dst.st_mode)
              && dst.st_uid == getuid() && (dst.st_mode & 077) == 0;
    printf("[%s] private state dir is owner-only: %s\n", dirOk ? "PASS" : "FAIL", dir ? dir.UTF8String : "(none)");
    if (!dirOk) failures++;

    BOOL selfPidOk = !pidIsDisplayOffKbd(getpid()) && !pidIsDisplayOffKbd(1) && !pidIsDisplayOffKbd(getppid());
    printf("[%s] pid check refuses self, launchd and the parent shell\n", selfPidOk ? "PASS" : "FAIL");
    if (!selfPidOk) failures++;

    if (dir) {
        NSString *link = [dir stringByAppendingPathComponent:@"self-test.link"];
        unlink(link.fileSystemRepresentation);
        BOOL linkOk = symlink("/dev/null", link.fileSystemRepresentation) == 0;
        int fd = linkOk ? openStateFile(@"self-test.link", O_WRONLY | O_CREAT | O_APPEND) : -1;
        BOOL noFollowOk = linkOk && fd < 0;
        if (fd >= 0) close(fd);
        unlink(link.fileSystemRepresentation);
        printf("[%s] state files are never opened through a symlink\n", noFollowOk ? "PASS" : "FAIL");
        if (!noFollowOk) failures++;
    }

    // Live WindowServer assertion readback
    gMouseOnlyProducts = [NSMutableSet setWithSet:mice];
    TickleSnapshot *live = readCurrentWindowServerTickle();
    if (live) {
        printf("[PASS] live WindowServer UserIsActive readback: kind=%s id=%u ts=%.0f name=\"%s\"\n",
               wakeKindName(live.kind), live.assertionId, live.updateTime, live.assertName.UTF8String);
    } else {
        printf("[INFO] live WindowServer UserIsActive currently absent (no recent HID tickle)\n");
    }

    printf("Self-test complete: %d failure(s)\n", failures);
    return failures == 0 ? 0 : 1;
}

int main(int argc, const char *argv[]) {
    // Auto-reap short-lived posix_spawn children (pmset, caffeinate) so they never linger as zombies
    signal(SIGCHLD, SIG_IGN);
    @autoreleasepool {
        BOOL dryRun = NO;
        BOOL wakeCmd = NO;
        BOOL statusCmd = NO;
        BOOL noSleepCall = NO;
        BOOL selfTest = NO;
        BOOL keepAwake = NO;
        int delayMs = 300;
        const char *verboseEnv = getenv("DESKLUX_LOG_VERBOSE");
        if (verboseEnv && strcmp(verboseEnv, "1") == 0) gLogDevices = YES;

        for (int i = 1; i < argc; i++) {
            NSString *arg = [NSString stringWithUTF8String:argv[i]];
            if ([arg isEqualToString:@"--dry-run"]) dryRun = YES;
            else if ([arg isEqualToString:@"--wake"]) wakeCmd = YES;
            else if ([arg isEqualToString:@"--status"]) statusCmd = YES;
            else if ([arg isEqualToString:@"--no-sleep-call"]) noSleepCall = YES;
            else if ([arg isEqualToString:@"--self-test"]) selfTest = YES;
            else if ([arg isEqualToString:@"--keep-awake"]) keepAwake = YES;
            else if ([arg isEqualToString:@"--log-devices"]) gLogDevices = YES;
            else if ([arg isEqualToString:@"--delay"] && i + 1 < argc) delayMs = atoi(argv[++i]);
        }

        if (selfTest) {
            return runSelfTest();
        }

        if (statusCmd) {
            pid_t pid = readPidFile(kPidName);
            BOOL running = pidIsDisplayOffKbd(pid);
            BOOL kaActive = (running && readPidFile(kKeepAwakeName) == pid);
            printf("{\"guard_running\":%s,\"pid\":%d,\"keep_awake\":%s,\"all_displays_asleep\":%s,\"displays\":\"%s\"}\n",
                   running ? "true" : "false",
                   running ? (int)pid : 0,
                   kaActive ? "true" : "false",
                   allDisplaysAsleep() ? "true" : "false",
                   displayStatesSummary().UTF8String);
            return 0;
        }

        if (wakeCmd) {
            gLogFP = openLogFile(NO);
            stopExistingInstance(YES);
            if (gLogFP) fclose(gLogFP);
            return 0;
        }

        gSeizedDevices = [NSMutableArray array];
        gKeyboardDevices = [NSMutableArray array];
        gMouseVidPids = [NSMutableSet set];
        gMouseOnlyProducts = [NSMutableSet set];
        gUnknownWakeTimes = [NSMutableArray array];

        if (dryRun) {
            logMsg(@"DRY RUN starting (keepAwake=%d). Displays: %@", keepAwake ? 1 : 0, displayStatesSummary());
            BOOL kaOk = YES;
            if (keepAwake) {
                IOPMAssertionID testAid = kIOPMNullAssertionID;
                IOReturn rc = IOPMAssertionCreateWithName(
                    kIOPMAssertionTypePreventUserIdleSystemSleep,
                    kIOPMAssertionLevelOn,
                    CFSTR("DeskLux Dry-Run Keep-Awake Test"),
                    &testAid
                );
                kaOk = (rc == kIOReturnSuccess && testAid != kIOPMNullAssertionID);
                if (kaOk) {
                    IOPMAssertionRelease(testAid);
                }
                logMsg(@"KeepAwakeAssertionTest=%s (rc=0x%x id=%u)", kaOk ? "OK" : "FAIL", rc, testAid);
            }
            setupHidManagers(YES);
            TickleSnapshot *live = readCurrentWindowServerTickle();
            logMsg(@"Live UserIsActive: kind=%s id=%u ts=%.0f name=\"%@\"",
                   live ? wakeKindName(live.kind) : "none",
                   live ? live.assertionId : 0,
                   live ? live.updateTime : 0.0,
                   live ? logAssertName(live.assertName) : @"");
            if (gPtrHidManager) {
                IOHIDManagerUnscheduleFromRunLoop(gPtrHidManager, CFRunLoopGetMain(), kCFRunLoopCommonModes);
                IOHIDManagerClose(gPtrHidManager, kIOHIDOptionsTypeNone);
                CFRelease(gPtrHidManager);
                gPtrHidManager = NULL;
            }
            if (gKbdHidManager) {
                IOHIDManagerUnscheduleFromRunLoop(gKbdHidManager, CFRunLoopGetMain(), kCFRunLoopCommonModes);
                IOHIDManagerClose(gKbdHidManager, kIOHIDOptionsTypeNone);
                CFRelease(gKbdHidManager);
                gKbdHidManager = NULL;
            }
            logMsg(@"DRY RUN complete (ListenEvent=%d PostEvent=%d KeepAwakeOk=%d mouseOnlyProducts=%@).",
                   CGPreflightListenEventAccess(), CGPreflightPostEventAccess(), kaOk ? 1 : 0, logDevSet(gMouseOnlyProducts));
            return kaOk ? 0 : 1;
        }

        // Replace any prior guard cleanly without waking displays
        stopExistingInstance(NO);

        gLogFP = openLogFile(YES);
        gActive = YES;
        gKeepAwake = keepAwake;
        gWokenByKeyboard = NO;
        gDisplaysEnteredSleep = NO;
        gStartTime = CFAbsoluteTimeGetCurrent();
        gLastSleepRequest = 0;
        gLastScreensDidSleep = 0;
        gWakeVerifyUntil = 0;

        NSApplication *app = [NSApplication sharedApplication];
        [app setActivationPolicy:NSApplicationActivationPolicyProhibited];

        writePidFile(kPidName);

        dispatch_source_t sigTerm = installSignalSource(SIGTERM, YES);
        dispatch_source_t sigInt  = installSignalSource(SIGINT,  YES);
        dispatch_source_t sigHup  = installSignalSource(SIGHUP,  YES);
        dispatch_source_t sigUsr1 = installSignalSource(SIGUSR1, NO);
        (void)sigTerm; (void)sigInt; (void)sigHup; (void)sigUsr1;

        logMsg(@"Starting display-off-kbd v2 (pid=%d, delay=%dms, keepAwake=%d). Initial displays: %@",
               getpid(), delayMs, gKeepAwake ? 1 : 0, displayStatesSummary());

        if (gKeepAwake) {
            acquireKeepAwakeAssertion();
        }

        setupHidManagers(NO);
        logMsg(@"Armed: seized=%lu pointer(s), watching=%lu keyboard(s), mouseOnlyProducts=%@",
               (unsigned long)gSeizedDevices.count,
               (unsigned long)gKeyboardDevices.count,
               logDevSet(gMouseOnlyProducts));

        // Snapshot baseline UserIsActive assertion right at launch
        TickleSnapshot *initSnap = readCurrentWindowServerTickle();
        if (initSnap) {
            recordBaselineTickle(initSnap, @"launch");
        }

        // Redundant CGEventTap to swallow any leaked pointer events & catch keyboard wake when unlocked
        CGEventMask mask =
            CGEventMaskBit(kCGEventKeyDown) |
            CGEventMaskBit(kCGEventFlagsChanged) |
            CGEventMaskBit(kCGEventMouseMoved) |
            CGEventMaskBit(kCGEventLeftMouseDown) |
            CGEventMaskBit(kCGEventLeftMouseUp) |
            CGEventMaskBit(kCGEventRightMouseDown) |
            CGEventMaskBit(kCGEventRightMouseUp) |
            CGEventMaskBit(kCGEventOtherMouseDown) |
            CGEventMaskBit(kCGEventOtherMouseUp) |
            CGEventMaskBit(kCGEventScrollWheel) |
            CGEventMaskBit(kCGEventLeftMouseDragged) |
            CGEventMaskBit(kCGEventRightMouseDragged);

        gEventTap = CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap,
                                     kCGEventTapOptionDefault, mask, eventTapCallback, NULL);
        if (gEventTap) {
            gEventTapSource = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, gEventTap, 0);
            CFRunLoopAddSource(CFRunLoopGetMain(), gEventTapSource, kCFRunLoopCommonModes);
            CGEventTapEnable(gEventTap, true);
            logMsg(@"CGEventTap active");
        } else {
            logMsg(@"WARNING: CGEventTapCreate returned NULL (relying on IOHIDManager + PowerAssertion + NSWorkspace)");
        }

        // Observe display sleep / wake notifications + screen unlock
        DisplayWatcher *watcher = [[DisplayWatcher alloc] init];
        NSNotificationCenter *wsNC = [[NSWorkspace sharedWorkspace] notificationCenter];
        [wsNC addObserver:watcher selector:@selector(onScreensDidSleep:) name:NSWorkspaceScreensDidSleepNotification object:nil];
        [wsNC addObserver:watcher selector:@selector(onScreensDidWake:) name:NSWorkspaceScreensDidWakeNotification object:nil];
        [[NSDistributedNotificationCenter defaultCenter] addObserver:watcher
                                                            selector:@selector(onScreenDidUnlock:)
                                                                name:@"com.apple.screenIsUnlocked"
                                                              object:nil];

        // Trigger display sleep after brief delay
        if (!noSleepCall) {
            dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(delayMs * NSEC_PER_MSEC)), dispatch_get_main_queue(), ^{
                if (gActive && !gWokenByKeyboard) {
                    runPmsetDisplaySleepNow();
                }
            });
        }

        // Safety monitor every 0.75s:
        //   1. ALWAYS check WindowServer UserIsActive for a keyboard/TouchID wake FIRST.
        //   2. Only re-sleep awake displays if not inside wake verification or sleep-settle cooldown.
        NSTimer *monitor = [NSTimer scheduledTimerWithTimeInterval:0.75 repeats:YES block:^(NSTimer * _Nonnull t) {
            (void)t;
            if (!gActive || gWokenByKeyboard) return;

            if (checkPowerAssertionForKeyboardWake(@"monitor-poll")) {
                return;
            }

            if (allDisplaysAsleep()) {
                if (!gDisplaysEnteredSleep) {
                    gDisplaysEnteredSleep = YES;
                    logMsg(@"Verified all displays asleep (%@)", displayStatesSummary());
                }
                return;
            }

            CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
            if (now - gStartTime <= 3.0) return;
            if (now < gWakeVerifyUntil) return;
            if (now - gLastSleepRequest < 2.5) return;
            if (now - gLastScreensDidSleep < 2.0) return;
            if (now - gLastKeyboardEvent < 1.0) return;

            TickleSnapshot *snap = readCurrentWindowServerTickle();
            if (snap && (snap.kind == WakeKindPointerOrTrackpad || snap.kind == WakeKindSynthetic)) {
                recordBaselineTickle(snap, @"monitor-suppressed");
            }
            logMsg(@"Monitor saw awake display without keyboard press (assertion=%s \"%@\", %@) — re-sleeping",
                   snap ? wakeKindName(snap.kind) : "none",
                   snap ? logAssertName(snap.assertName) : @"",
                   displayStatesSummary());
            runPmsetDisplaySleepNow();
        }];
        (void)monitor;

        [app run];
    }
    return 0;
}
