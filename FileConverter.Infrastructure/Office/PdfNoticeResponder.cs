using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Automation;

namespace FileConverter.Infrastructure.Office;

/// <summary>
/// Word announces "Word will now convert your PDF to an editable document" from a separate process and waits for OK,
/// even when alerts are switched off. The user has already asked for exactly that conversion, so this answers the
/// notice for conversions we start. The user's own Word settings are left alone.
/// </summary>
internal static class PdfNoticeResponder
{
    private const string NoticeProcess = "PDFREFLOW";
    private const string OkButtonId = "1"; // IDOK, the same in every Office language

    public static async Task WatchAsync(CancellationToken ct)
    {
        var startedAt = DateTime.Now.AddSeconds(-1);
        while (!ct.IsCancellationRequested)
        {
            foreach (var process in Process.GetProcessesByName(NoticeProcess))
            {
                using (process)
                {
                    try
                    {
                        if (process.StartTime >= startedAt) PressOk(process.Id);
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ElementNotAvailableException
                                                   or ElementNotEnabledException or System.Runtime.InteropServices.COMException)
                    {
                        // The process or its window closed while we were looking.
                    }
                }
            }
            try { await Task.Delay(300, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static void PressOk(int processId)
    {
        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
        foreach (AutomationElement window in windows)
        {
            var ok = window.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.AutomationIdProperty, OkButtonId)));
            if (ok != null && ok.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) ((InvokePattern)pattern).Invoke();
        }
    }
}
