using System.Diagnostics;
using CliWrap;
using FileConverter.Core.Interfaces;

namespace FileConverter.Infrastructure.Documents;

/// <summary>Prints HTML to PDF with the Edge (or Chrome) already on the computer, so styling, fonts and images are kept.</summary>
public class BrowserPdfRenderer : IDisposable
{
    private readonly IBinaryLocator _binaryLocator;

    // Setting up a new browser profile takes far longer than printing, so one is kept for the life of the app.
    // A profile can only be used by one browser at a time.
    private readonly string _profile = Path.Combine(Path.GetTempPath(), "FileConverter", "browser_" + Guid.NewGuid().ToString("N"));
    private readonly SemaphoreSlim _turn = new(1, 1);

    public BrowserPdfRenderer(IBinaryLocator binaryLocator) => _binaryLocator = binaryLocator;

    private string? Browser => _binaryLocator.FindBinary("msedge") ?? _binaryLocator.FindBinary("chrome");
    public bool IsAvailable => Browser != null;

    public async Task RenderAsync(string htmlPath, string pdfPath, CancellationToken ct)
    {
        var browser = Browser ?? throw new InvalidOperationException("Microsoft Edge or Google Chrome is needed to create this PDF.");
        await _turn.WaitAsync(ct);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await CliWrap.Cli.Wrap(browser)
                    .WithArguments(a => a
                        .Add("--headless").Add("--disable-gpu").Add("--no-first-run").Add("--disable-extensions")
                        .Add("--user-data-dir=" + _profile)
                        .Add("--no-pdf-header-footer")
                        .Add("--print-to-pdf=" + Path.GetFullPath(pdfPath))
                        .Add(new Uri(Path.GetFullPath(htmlPath)).AbsoluteUri))
                    .WithValidation(CommandResultValidation.None)
                    .ExecuteAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Creating the PDF took too long.");
            }
        }
        finally
        {
            _turn.Release();
        }

        if (!File.Exists(pdfPath)) throw new InvalidOperationException("The browser could not turn this document into a PDF.");
    }

    public void Dispose()
    {
        _turn.Dispose();
        try { if (Directory.Exists(_profile)) Directory.Delete(_profile, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* temp folder */ }
        GC.SuppressFinalize(this);
    }
}
