using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;

namespace ResolveDuck.App.Resolve;

internal static class AccessibilityProbe
{
    private static readonly HashSet<string> TransportNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Play", "Play Forward", "Play Reverse", "Reverse Play", "Pause", "Stop"
    };

    // UI Automation calls enter the provider's process and can block too. Run them
    // only on demand in an isolated child, never from the transport or UI thread.
    internal static async Task<string> RunAsync()
    {
        using var resolve = StudioScript.FindResolve();
        var window = resolve?.MainWindowHandle ?? 0;
        if (window == 0)
        {
            return "UI Automation · open the Resolve editing window first";
        }

        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add("--probe-resolve-accessibility");
        start.ArgumentList.Add(window.ToInt64().ToString(CultureInfo.InvariantCulture));
        using var child = Process.Start(start);
        if (child is null)
        {
            return "UI Automation · worker could not start";
        }

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var result = await child.StandardOutput.ReadToEndAsync(budget.Token).ConfigureAwait(false);
            await child.WaitForExitAsync(budget.Token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(result) ? "UI Automation · worker returned no result" : result.Trim();
        }
        catch (OperationCanceledException)
        {
            if (!child.HasExited)
            {
                child.Kill();
            }

            return "UI Automation · provider probe timed out after 5 s";
        }
    }

    internal static string Inspect(nint window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            var names = TransportNames.Select(name => (Condition)new PropertyCondition(
                AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase)).ToArray();
            var elements = root.FindAll(TreeScope.Descendants, new OrCondition(names));
            List<string> candidates = [];
            foreach (AutomationElement element in elements)
            {
                var name = element.Current.Name;
                if (!TransportNames.Contains(name.Trim()))
                {
                    continue;
                }

                var toggle = element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggled)
                    ? ((TogglePattern)toggled).Current.ToggleState.ToString() : "none";
                var selection = element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selected)
                    ? ((SelectionItemPattern)selected).Current.IsSelected.ToString() : "none";
                var invoke = (bool)element.GetCurrentPropertyValue(AutomationElement.IsInvokePatternAvailableProperty);
                var bounds = element.Current.BoundingRectangle;
                var controlType = element.Current.ControlType.ProgrammaticName;
                candidates.Add($"{name.Trim()} · {controlType} · {bounds.X:F0},{bounds.Y:F0} · " +
                    $"Toggle={toggle} · Selected={selection} · Invoke={invoke}");
                if (candidates.Count >= 18)
                {
                    break;
                }
            }

            return candidates.Count == 0 ? "UI Automation · no named transport button candidates exposed" :
                "UI Automation candidates · compare stopped and playing states\n" + string.Join('\n', candidates);
        }
        catch (Exception error)
        {
            return $"UI Automation · {error.GetType().Name}";
        }
    }
}
