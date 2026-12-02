-- Extracted from ~/.hammerspoon/init.lua (Desk Off + DeskLux 3-Display Brightness Sync)

-- 12. Desk Off: Turn Off All Displays (Legion + MacBook XDR + ASUS PG32UCDP) & Mute Sonos Beam (⌃⌥⌘ 0)
-- Phase 1 runs immediately (Sonos Beam hardware mute + non-SPDIF Mac mute + WarpKM release + Legion Peer Mesh display-off)
-- while waiting cleanly for Ctrl/Opt/Cmd modifier release so lifting keys off the chord never self-wakes display-off-kbd.
DeskOffCtrl = {
  inFlight = false,
  modTimer = nil,
  failsafeTimer = nil,
}

local function clearDeskOffTimers()
  if DeskOffCtrl.modTimer then
    DeskOffCtrl.modTimer:stop()
    DeskOffCtrl.modTimer = nil
  end
  if DeskOffCtrl.failsafeTimer then
    DeskOffCtrl.failsafeTimer:stop()
    DeskOffCtrl.failsafeTimer = nil
  end
end

local function anyModifierHeld()
  local m = hs.eventtap.checkKeyboardModifiers()
  return (m.ctrl or m.alt or m.cmd or m.shift or m.fn) and true or false
end

function deskOffAllDisplaysAndMute(dryRun)
  if DeskOffCtrl.inFlight then return "in_flight" end
  DeskOffCtrl.inFlight = true
  clearDeskOffTimers()

  local home = os.getenv("HOME")
  -- Helpers ship inside DeskLux.app (macos/install.sh); ~/.local/bin is the fallback for older installs.
  local appContents = "/Applications/DeskLux.app/Contents"
  local function bundledOr(bundled, legacy)
    if hs.fs.attributes(bundled) then return bundled end
    return legacy
  end
  local deskOffBin = bundledOr(appContents .. "/Resources/bin/desk-off", home .. "/.local/bin/desk-off")
  local displayOffKbdBin = bundledOr(appContents .. "/Helpers/display-off-kbd", home .. "/.local/bin/display-off-kbd")

  if not dryRun then
    SonosBeamCtrl.muted = true
    SonosBeamCtrl.mutedBySleep = false
    notifyBeamApp()
    agentHUD("🌙 Desk Off — Muting speaker & turning off all displays…", 0.9)
  end

  local phase1Done = false
  local modsReleased = not anyModifierHeld()
  local phase2Fired = false
  local startedAt = hs.timer.secondsSinceEpoch()

  local function maybeFirePhase2()
    if phase2Fired then return end
    if not (phase1Done and modsReleased) then return end
    phase2Fired = true
    clearDeskOffTimers()

    if dryRun then
      hs.task.new(displayOffKbdBin, function(code, out, err)
        DeskOffCtrl.inFlight = false
        print("[DeskOff dry-run] display-off-kbd rc=" .. tostring(code) .. " " .. tostring(out or "") .. tostring(err or ""))
      end, { "--dry-run" }):start()
      return
    end

    -- Brief 100ms settle after key release & Legion off, then launch display-off-kbd directly under Hammerspoon TCC
    hs.timer.doAfter(0.10, function()
      hs.task.new(displayOffKbdBin, nil, { "--delay", "150" }):start()
      notifyBeamApp()
      DeskOffCtrl.inFlight = false
    end)
  end

  local p1Args = { "--no-mac", "--from-hs", "--json" }
  if dryRun then table.insert(p1Args, "--dry-run") end

  hs.task.new(deskOffBin, function(code, out, err)
    phase1Done = true
    if not dryRun then notifyBeamApp() end
    print("[DeskOff] phase1 rc=" .. tostring(code) .. " " .. tostring(out or err or ""):gsub("%s+", " "))
    maybeFirePhase2()
  end, p1Args):start()

  if not modsReleased then
    DeskOffCtrl.modTimer = hs.timer.doEvery(0.035, function()
      local elapsed = hs.timer.secondsSinceEpoch() - startedAt
      if not anyModifierHeld() or elapsed >= 2.5 then
        modsReleased = true
        if DeskOffCtrl.modTimer then
          DeskOffCtrl.modTimer:stop()
          DeskOffCtrl.modTimer = nil
        end
        maybeFirePhase2()
      end
    end)
  end

  -- Failsafe: never hang even if Tailscale or Peer Mesh stalls
  DeskOffCtrl.failsafeTimer = hs.timer.doAfter(2.8, function()
    phase1Done = true
    modsReleased = true
    maybeFirePhase2()
  end)

  return dryRun and "desk_off_dry_run_started" or "desk_off_started"
end

hs.hotkey.bind(hyper, "0", function() deskOffAllDisplaysAndMute() end)


-- 13. DeskLux Sovereign 3-Display Brightness Sync (⌃⌥⌘ - / = / L)
local DESKLUX_NATIVE_BIN = "/Applications/DeskLux.app/Contents/MacOS/DeskLux"
local DESK_BRIGHTNESS_FALLBACK = os.getenv("HOME") .. "/.local/bin/desk-brightness"
local function resolveDeskLuxBin()
  if hs.fs.attributes(DESKLUX_NATIVE_BIN) then
    return DESKLUX_NATIVE_BIN
  end
  return DESK_BRIGHTNESS_FALLBACK
end

DeskLuxCtrl = DeskLuxCtrl or { pendingStep = 0, timer = nil, inFlight = false, patchCanvas = nil }

local function runDeskLuxStep()
  if DeskLuxCtrl.inFlight or DeskLuxCtrl.pendingStep == 0 then return end
  local delta = DeskLuxCtrl.pendingStep
  DeskLuxCtrl.pendingStep = 0
  DeskLuxCtrl.inFlight = true
  local arg = (delta > 0 and ("+" .. tostring(delta)) or tostring(delta))
  hs.task.new(resolveDeskLuxBin(), function(code, out, err)
    DeskLuxCtrl.inFlight = false
    if DeskLuxCtrl.pendingStep ~= 0 then
      runDeskLuxStep()
    end
  end, { "step", arg, "--osd" }):start()
end

function deskLuxStep(delta)
  DeskLuxCtrl.pendingStep = DeskLuxCtrl.pendingStep + (delta or 1)
  if DeskLuxCtrl.timer then DeskLuxCtrl.timer:stop() end
  DeskLuxCtrl.timer = hs.timer.doAfter(0.035, runDeskLuxStep)
end

function deskLuxSyncFromMac()
  hs.task.new(resolveDeskLuxBin(), function(code, out, err)
    local msg = (out or ""):gsub("%s+$", "")
    -- Native DeskLux.app shows the translucent OSD pill via DistributedNotification;
    -- fall back to hs.alert only if DeskLux.app isn't running.
    if code == 0 and #msg > 0 and not hs.application.get("DeskLux") then
      hs.alert.show("☀ " .. msg, 1.4)
    end
  end, { "sync", "--osd" }):start()
end

function deskLuxStopPatch()
  if DeskLuxCtrl.patchTimer then
    DeskLuxCtrl.patchTimer:stop()
    DeskLuxCtrl.patchTimer = nil
  end
  if DeskLuxCtrl.patchCanvas then
    DeskLuxCtrl.patchCanvas:delete()
    DeskLuxCtrl.patchCanvas = nil
  end
  DeskLuxCtrl.patchMode = nil
end

function deskLuxSetPatch(mode, subtitle)
  mode = tostring(mode or "split"):lower()
  if mode == "off" or mode == "close" or mode == "none" then
    deskLuxStopPatch()
    return "patch_closed"
  end

  deskLuxStopPatch()
  local scr = hs.screen.find("Built%-in") or hs.screen.primaryScreen()
  local f = scr:fullFrame()
  local w, h = f.w, f.h
  local c = hs.canvas.new({ x = f.x, y = f.y, w = w, h = h })
  c:level(hs.canvas.windowLevels.floating + 2)

  local elems = {}
  if mode == "white" then
    table.insert(elems, { type = "rectangle", action = "fill", fillColor = { red = 1, green = 1, blue = 1, alpha = 1 }, frame = { x = 0, y = 0, w = w, h = h } })
    table.insert(elems, { type = "text", text = "100% FULL-SCREEN WHITE", textColor = { white = 0.78 }, textSize = 20, textAlignment = "center", frame = { x = 0, y = h/2 - 16, w = w, h = 32 } })
  elseif mode == "gray" then
    table.insert(elems, { type = "rectangle", action = "fill", fillColor = { red = 0.5, green = 0.5, blue = 0.5, alpha = 1 }, frame = { x = 0, y = 0, w = w, h = h } })
    table.insert(elems, { type = "text", text = "50% FULL-SCREEN NEUTRAL GRAY", textColor = { white = 0.68 }, textSize = 20, textAlignment = "center", frame = { x = 0, y = h/2 - 16, w = w, h = 32 } })
  elseif mode == "ui" then
    local hw = w / 2
    table.insert(elems, { type = "rectangle", action = "fill", fillColor = { red = 0.98, green = 0.98, blue = 0.98, alpha = 1 }, frame = { x = 0, y = 0, w = hw, h = h } })
    table.insert(elems, { type = "text", text = "Light Document Surface (#FAFAFA)\n\nThe quick brown fox jumps over the lazy dog. 0123456789 — Compare paper comfort, contrast, and white-point warmth across all three displays.", textColor = { red = 0.12, green = 0.14, blue = 0.17, alpha = 1 }, textSize = 17, frame = { x = 48, y = h/2 - 80, w = hw - 96, h = 180 } })
    table.insert(elems, { type = "rectangle", action = "fill", fillColor = { red = 0.071, green = 0.086, blue = 0.118, alpha = 1 }, frame = { x = hw, y = 0, w = hw, h = h } })
    table.insert(elems, { type = "text", text = "Dark IDE Surface (#12161E)\n\nThe quick brown fox jumps over the lazy dog. 0123456789 — Verify crisp typography readability and shadow separation across OLED and Mini-LED panels.", textColor = { red = 0.88, green = 0.91, blue = 0.95, alpha = 1 }, textSize = 17, frame = { x = hw + 48, y = h/2 - 80, w = hw - 96, h = 180 } })
  else
    -- Default: "split" — 62% Pure Paper White + 38% 6-step Luminance Ramp Strip
    local topH = math.floor(h * 0.62)
    local botH = h - topH
    table.insert(elems, { type = "rectangle", action = "fill", fillColor = { red = 1, green = 1, blue = 1, alpha = 1 }, frame = { x = 0, y = 0, w = w, h = topH } })
    table.insert(elems, { type = "text", text = "100% SDR PAPER WHITE", textColor = { red = 0.14, green = 0.14, blue = 0.14, alpha = 0.85 }, textSize = 22, textAlignment = "center", frame = { x = 0, y = topH/2 - 26, w = w, h = 30 } })
    table.insert(elems, { type = "text", text = "Compare perceived white brightness across all three displays at normal viewing distance", textColor = { red = 0.35, green = 0.35, blue = 0.35, alpha = 0.85 }, textSize = 14, textAlignment = "center", frame = { x = 0, y = topH/2 + 8, w = w, h = 24 } })
    local steps = {
      { 0.85, "85% WHITE",      0.13 },
      { 0.65, "65% LIGHT GRAY", 0.10 },
      { 0.50, "50% MID GRAY",   0.98 },
      { 0.25, "25% DARK GRAY",  0.90 },
      { 0.10, "10% NEAR BLACK", 0.80 },
      { 0.00, "0% BLACK",       0.62 },
    }
    local sw = w / #steps
    for idx, st in ipairs(steps) do
      local x = (idx - 1) * sw
      table.insert(elems, { type = "rectangle", action = "fill", fillColor = { white = st[1], alpha = 1 }, frame = { x = x, y = topH, w = sw + 1, h = botH } })
      table.insert(elems, { type = "text", text = st[2], textColor = { white = st[3], alpha = 1 }, textSize = 12.5, textAlignment = "center", frame = { x = x, y = topH + 18, w = sw, h = 22 } })
    end
  end

  -- Top-left live identity badge (below MacBook notch safe area: y = 44)
  table.insert(elems, { type = "rectangle", action = "fill", roundedRectRadii = { xRadius = 12, yRadius = 12 }, fillColor = { red = 0.07, green = 0.086, blue = 0.118, alpha = 0.88 }, strokeColor = { white = 1, alpha = 0.24 }, strokeWidth = 1, frame = { x = 22, y = 44, w = 290, h = 54 } })
  table.insert(elems, { type = "text", text = "☀ MacBook Pro Liquid Retina XDR", textColor = { red = 1, green = 0.72, blue = 0.30, alpha = 1 }, textSize = 13.5, frame = { x = 36, y = 52, w = 264, h = 20 } })
  local valIdx = #elems + 1
  table.insert(elems, { id = "liveReadout", type = "text", text = (subtitle and #subtitle > 0) and subtitle or "BetterDisplay Live", textColor = { red = 0.78, green = 0.82, blue = 0.88, alpha = 1 }, textSize = 12, frame = { x = 36, y = 73, w = 264, h = 18 } })

  -- Top-right dismiss pill (click to close on Mac)
  table.insert(elems, { id = "dismissBtn", type = "rectangle", action = "fill", roundedRectRadii = { xRadius = 10, yRadius = 10 }, fillColor = { red = 0.07, green = 0.086, blue = 0.118, alpha = 0.88 }, strokeColor = { white = 1, alpha = 0.24 }, strokeWidth = 1, trackMouseUp = true, frame = { x = w - 210, y = 44, w = 188, h = 36 } })
  table.insert(elems, { type = "text", text = "✕ Click here to close", textColor = { white = 0.95, alpha = 1 }, textSize = 12, textAlignment = "center", frame = { x = w - 210, y = 53, w = 188, h = 20 } })

  c:appendElements(table.unpack(elems))
  c:mouseCallback(function(canvas, msg, id)
    if msg == "mouseUp" and id == "dismissBtn" then
      deskLuxStopPatch()
    end
  end)
  c:show()
  DeskLuxCtrl.patchCanvas = c
  DeskLuxCtrl.patchMode = mode

  -- Live local poll of BetterDisplay HTTP (:55777) every 400ms while overlay is open
  DeskLuxCtrl.patchTimer = hs.timer.doEvery(0.4, function()
    if not DeskLuxCtrl.patchCanvas then return end
    hs.http.asyncGet("http://127.0.0.1:55777/get?name=Retina&brightnessNits", nil, function(status, body)
      if status == 200 and body and DeskLuxCtrl.patchCanvas then
        local n = tonumber(body:match("[%d%.]+"))
        if n then
          DeskLuxCtrl.patchCanvas[valIdx].text = string.format("%.1f nits · BetterDisplay Live", n)
        end
      end
    end)
  end)

  return "patch_opened:" .. mode
end

function deskLuxTogglePatch()
  if DeskLuxCtrl.patchCanvas then
    deskLuxStopPatch()
    return "patch_closed"
  end
  return deskLuxSetPatch("split", "")
end

hs.hotkey.bind(hyper, "-", function() deskLuxStep(-1) end, nil, function() deskLuxStep(-1) end)
hs.hotkey.bind(hyper, "=", function() deskLuxStep(1) end, nil, function() deskLuxStep(1) end)
hs.hotkey.bind(hyper, "L", function() deskLuxSyncFromMac() end)

print("[Hammerspoon] DeskLux + Desk Off loaded.")
