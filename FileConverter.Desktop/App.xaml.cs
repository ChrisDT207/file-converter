using System.Windows;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Services;
using FileConverter.Desktop.Bridge;
using FileConverter.Desktop.Services;
using FileConverter.Infrastructure.Cli;
using FileConverter.Infrastructure.Converters;
using FileConverter.Infrastructure.Documents;
using FileConverter.Infrastructure.FileSystem;
using FileConverter.Infrastructure.Office;
using FileConverter.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FileConverter.Desktop;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            MessageBox.Show($"Unhandled Error: {args.ExceptionObject}", "FileConverter Error", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        DispatcherUnhandledException += (s, args) =>
        {
            MessageBox.Show($"Application Error: {args.Exception.Message}\n{args.Exception.StackTrace}", "FileConverter Error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        mainWindow.Show();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // Logging
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // Binary Locator
        services.AddSingleton<IBinaryLocator, BinaryLocator>();

        // Infrastructure Layer - Base Services
        services.AddSingleton<IFileSystemService, FileSystemService>();
        services.AddTransient<IDocumentMergeService, DocumentMergeService>();
        services.AddTransient<IDocumentSplitService, DocumentSplitService>();
        services.AddSingleton<BrowserPdfRenderer>();

        // Hidden Office instances, shared by all conversions and closed when idle or on exit
        services.AddSingleton<WordApp>();
        services.AddSingleton<ExcelApp>();
        services.AddSingleton<PowerPointApp>();

        // Extensible IFileConverter Engine Adapters
        services.AddTransient<IFileConverter, PowerPointConverter>();
        services.AddTransient<IFileConverter, WordConverter>();
        services.AddTransient<IFileConverter, ExcelConverter>();
        services.AddTransient<IFileConverter, FfmpegConverter>();
        services.AddTransient<IFileConverter, LibreOfficeConverter>();
        services.AddTransient<IFileConverter, PandocConverter>();
        services.AddTransient<IFileConverter, ImageMagickConverter>();
        services.AddTransient<IFileConverter, ArchiveConverter>();
        services.AddTransient<IFileConverter, AssimpModelConverter>();
        services.AddTransient<IFileConverter, WindowsMediaConverter>();
        services.AddTransient<IFileConverter, DocumentConverter>();
        services.AddTransient<IFileConverter, DataConverter>();
        services.AddTransient<IFileConverter, PdfConverter>();
        services.AddTransient<IFileConverter, PresentationTextConverter>();
        services.AddTransient<IFileConverter, PresentationFallbackConverter>();
        services.AddTransient<IFileConverter, PdfTextConverter>();

        // Core Business Logic Layer
        services.AddTransient<IConversionOrchestrator, ConversionOrchestrator>();

        // Desktop Presentation Layer
        services.AddSingleton<INativeDialogService, NativeDialogService>();
        services.AddSingleton<IpcBridge>();
        services.AddTransient<MainWindow>();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }
}
