using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FileConverter.Infrastructure.Office;

/// <summary>
/// Owns one hidden Office application on its own STA thread and runs jobs on it one at a time. The application is
/// started on first use, reused for the files that follow, and closed after a short idle period.
/// </summary>
public abstract class OfficeApp : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);

    private readonly string _progId;
    private readonly object _gate = new();
    private Worker? _worker;

    protected OfficeApp(string progId) => _progId = progId;

    public bool IsInstalled => Type.GetTypeFromProgID(_progId) != null;

    /// <summary>Applies the settings for unattended use (no prompts, macros disabled).</summary>
    protected abstract void Configure(dynamic app);
    protected abstract void Quit(dynamic app);

    /// <summary>Process id of the instance we started, or 0 when it cannot be determined with certainty.</summary>
    protected abstract int GetProcessId(dynamic app);

    public async Task RunAsync(Action<dynamic> job, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Worker worker;
        lock (_gate)
        {
            if (_worker == null || !_worker.TryEnqueue(job, done))
            {
                _worker = new Worker(this);
                _worker.TryEnqueue(job, done);
            }
            worker = _worker;
        }

        try
        {
            await done.Task.WaitAsync(JobTimeout, ct);
        }
        catch (TimeoutException)
        {
            lock (_gate) if (_worker == worker) _worker = null;
            worker.Abandon();
            throw new TimeoutException("The Office application stopped responding while converting this file.");
        }
    }

    public void Dispose()
    {
        Worker? worker;
        lock (_gate) { worker = _worker; _worker = null; }
        worker?.Stop();
        GC.SuppressFinalize(this);
    }

    protected static int ProcessIdFromWindow(int hwnd)
    {
        GetWindowThreadProcessId(new IntPtr(hwnd), out var pid);
        return (int)pid;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private sealed class Worker
    {
        private readonly OfficeApp _owner;
        private readonly BlockingCollection<(Action<dynamic> Job, TaskCompletionSource Done)> _queue = new();
        private readonly Thread _thread;
        private volatile int _processId;

        public Worker(OfficeApp owner)
        {
            _owner = owner;
            _thread = new Thread(Loop) { IsBackground = true, Name = owner._progId };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        // Called under the owner's gate, as is CloseWhenIdle, so a job can never land in a queue that just closed.
        public bool TryEnqueue(Action<dynamic> job, TaskCompletionSource done)
        {
            if (_queue.IsAddingCompleted) return false;
            _queue.Add((job, done));
            return true;
        }

        public void Stop()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(10));
        }

        public void Abandon()
        {
            _queue.CompleteAdding();
            if (_processId == 0) return;
            try { Process.GetProcessById(_processId).Kill(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        private bool CloseWhenIdle()
        {
            lock (_owner._gate)
            {
                if (_queue.Count > 0) return false;
                _queue.CompleteAdding();
                return true;
            }
        }

        private void Loop()
        {
            dynamic? app = null;
            try
            {
                while (true)
                {
                    if (!_queue.TryTake(out var item, IdleTimeout))
                    {
                        if (_queue.IsCompleted || CloseWhenIdle()) break;
                        continue;
                    }

                    try
                    {
                        app ??= Start();
                        item.Job(app);
                        item.Done.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        item.Done.TrySetException(ex);
                        // The application itself may be gone; begin with a fresh one next time.
                        if (ex is COMException { HResult: unchecked((int)0x800706BA) or unchecked((int)0x80010108) or unchecked((int)0x800706BE) }) app = null;
                    }
                }
            }
            finally
            {
                if (app != null)
                {
                    try { _owner.Quit(app); }
                    catch (COMException) { /* already closed */ }
                    Marshal.FinalReleaseComObject(app);
                }
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        private dynamic Start()
        {
            var type = Type.GetTypeFromProgID(_owner._progId)
                       ?? throw new InvalidOperationException($"{_owner._progId} is not installed.");
            dynamic app = Activator.CreateInstance(type)!;
            _owner.Configure(app);
            try { _processId = _owner.GetProcessId(app); }
            catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { _processId = 0; }
            return app;
        }
    }
}

public sealed class WordApp : OfficeApp
{
    public WordApp() : base("Word.Application") { }

    protected override void Configure(dynamic app)
    {
        app.Visible = false;
        app.DisplayAlerts = 0;
        app.AutomationSecurity = 3; // msoAutomationSecurityForceDisable
    }

    protected override void Quit(dynamic app) => app.Quit(0);

    protected override int GetProcessId(dynamic app)
    {
        dynamic doc = app.Documents.Add();
        int pid = ProcessIdFromWindow((int)app.ActiveWindow.Hwnd);
        doc.Close(0);
        return pid;
    }
}

public sealed class ExcelApp : OfficeApp
{
    public ExcelApp() : base("Excel.Application") { }

    protected override void Configure(dynamic app)
    {
        app.Visible = false;
        app.DisplayAlerts = false;
        app.AskToUpdateLinks = false;
        app.AutomationSecurity = 3;
    }

    protected override void Quit(dynamic app) => app.Quit();
    protected override int GetProcessId(dynamic app) => ProcessIdFromWindow((int)app.Hwnd);
}

public sealed class PowerPointApp : OfficeApp
{
    public PowerPointApp() : base("PowerPoint.Application") { }

    protected override void Configure(dynamic app)
    {
        app.DisplayAlerts = 1; // ppAlertsNone
        app.AutomationSecurity = 3;
    }

    // PowerPoint only ever runs once: this may be the window the user is working in, so leave it open if it is in use.
    protected override void Quit(dynamic app)
    {
        if ((int)app.Presentations.Count == 0 && (int)app.Visible == 0) app.Quit();
    }

    protected override int GetProcessId(dynamic app) => 0;
}
