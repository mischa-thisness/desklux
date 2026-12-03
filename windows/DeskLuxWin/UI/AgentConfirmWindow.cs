using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DeskLuxWin.Services;

namespace DeskLuxWin.UI;

/// <summary>
/// Asks the user to allow a sensitive agent action (peer change, config push, workstation lock).
/// Deny is the default button, closing the window denies, and the window closes itself (deny) when the
/// countdown ends or the agent server stops waiting.
/// </summary>
public sealed class AgentConfirmWindow : Window
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _countdown;
    private readonly System.Windows.Controls.Button _deny;
    private int _secondsLeft;

    private AgentConfirmWindow(AgentConfirmRequest request)
    {
        Title = "DeskLux: allow agent action?";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;
        _secondsLeft = Math.Max(1, request.TimeoutSeconds);

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "An AI agent wants to do something that needs your approval:",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = request.Message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        });

        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var allow = new System.Windows.Controls.Button { Content = "Allow", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
        _deny = new System.Windows.Controls.Button { MinWidth = 110, IsDefault = true, IsCancel = true, Padding = new Thickness(10, 4, 10, 4) };
        allow.Click += (_, _) => Finish(true);
        _deny.Click += (_, _) => Finish(false);
        buttons.Children.Add(allow);
        buttons.Children.Add(_deny);
        panel.Children.Add(buttons);
        Content = panel;
        Background = System.Windows.SystemColors.WindowBrush;
        UpdateDenyLabel();

        _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) =>
        {
            _secondsLeft--;
            if (_secondsLeft <= 0) Finish(false);
            else UpdateDenyLabel();
        };
        Loaded += (_, _) =>
        {
            _countdown.Start();
            Activate();
            _deny.Focus();
        };
        Closed += (_, _) =>
        {
            _countdown.Stop();
            _result.TrySetResult(false);
        };
    }

    private void UpdateDenyLabel() => _deny.Content = $"Deny ({_secondsLeft})";

    private void Finish(bool allowed)
    {
        _result.TrySetResult(allowed);
        if (IsVisible) Close();
    }

    /// <summary>Shows the prompt on the calling (UI) thread; completes with true only when the user clicks Allow.</summary>
    public static Task<bool> AskAsync(AgentConfirmRequest request, CancellationToken ct)
    {
        var window = new AgentConfirmWindow(request);
        var registration = ct.Register(() => window.Dispatcher.BeginInvoke(() => window.Finish(false)));
        window._result.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        window.Show();
        return window._result.Task;
    }
}
