using Serilog;
using System.Threading;
using System.Windows;
using VoicePipe.Bootstrapper;
using VoicePipe.Sinks;

namespace VoicePipe;

public partial class App : Application
{
    // ★ 单实例互斥锁：防止更新安装 / 开机自启时同时跑多个 VoicePipe
    private static Mutex? _singleInstanceMutex;
    private static int _shutdownRequested;

    /// <summary>Requests the single explicit exit path used by updates and other non-window exits.</summary>
    public static void RequestShutdown(int exitCode = 0)
    {
        Interlocked.Exchange(ref _shutdownRequested, 1);
        Current?.Shutdown(exitCode);
    }

    public static bool IsShutdownRequested => Volatile.Read(ref _shutdownRequested) != 0;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 单实例检查
        _singleInstanceMutex = new Mutex(true, "VoicePipe_SingleInstance_B4F2A3C1", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("VoicePipe 已在运行中。", "VoicePipe", MessageBoxButton.OK, MessageBoxImage.Information);
            RequestShutdown(0);
            return;
        }

        // 系统关机/注销时通过统一关停路径进入退出清理（避免被 MinimizeToTray 拦截丢设置）。
        SessionEnding += (_, _) => RequestShutdown();

        // ★ 先初始化 Serilog，再注册异常处理器。
        //   原顺序是先注册 handler 再初始化 Logger，若 OnStartup 极早期（handler 已注册、Logger 未赋值）抛异常，
        //   Log.Fatal 会写入默认的 SilentLogger（什么都不写），日志丢失。现在 Logger 先就绪，handler 才能正常记日志。
        // ★ 日志文件名含启动时间序号（精确到秒），防止同日多次启动追加到同一文件导致取证困难。
        string logStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string logPath = System.IO.Path.Combine(AppContext.BaseDirectory, "logs", $"voicepipe-{logStamp}.log");
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                logPath,
                rollingInterval: RollingInterval.Infinite, // 文件名已含时间序号，不按天滚动
                retainedFileCountLimit: 50,
                flushToDiskInterval: TimeSpan.Zero, // ★ 每条日志立即 flush 到磁盘（卡死时也能看到最后一条）
                shared: true) // ★ 允许日志控制台等其他进程同时读取
            .WriteTo.Sink(InMemoryLogSink.Instance)
            .CreateLogger();

        Log.Information("VoicePipe 启动");

        // 全局未捕获异常处理：防止静默闪退
        DispatcherUnhandledException += (s, args) =>
        {
            Log.Fatal(args.Exception, "未捕获的 UI 线程异常");
            Log.CloseAndFlush(); // ★ 崩溃时立即刷入磁盘
            MessageBox.Show(
                $"VoicePipe 遇到错误：\n\n{args.Exception.Message}\n\n详细信息已记录到日志文件。",
                "VoicePipe 错误", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            // ★ OnExplicitShutdown 模式下，仅设 Handled=true 进程不会退出（无窗口、Mutex 不释放，
            //   下次启动被判"已在运行中"）。通过 RequestShutdown(1) 走统一退出清理并终止进程。
            RequestShutdown(1);
        };

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                Log.Fatal(ex, "未捕获的非UI线程异常");
            Log.CloseAndFlush(); // ★ 后台线程崩溃时立即刷入磁盘
        };

        base.OnStartup(e);

        // ShutdownMode 为 OnExplicitShutdown：应用只会在显式调用 Application.Current.Shutdown()
        // 时退出，因此隐藏主窗口（最小化到托盘）不会终止进程。正常的退出路径（关闭到托盘 / 托盘退出）
        // 由 MainWindow 的关闭处理负责（任务 9.2 / 9.3）。下面的启动错误路径必须显式调用 Shutdown，
        // 否则进程会在没有窗口的情况下挂起。

        // Record basic prerequisites only. Optional process loopback and AEC reference
        // capabilities are determined by their native runtime calls when the user starts audio.
        _ = DependencyChecker.Check();

        try
        {
            var mainWindow = new UI.MainWindow();
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "MainWindow 启动失败");
            MessageBox.Show(
                $"VoicePipe 启动失败：\n\n{ex.Message}\n\n{ex.InnerException?.Message}",
                "启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
            // MainWindow 构造失败：显式关闭，避免在 OnExplicitShutdown 下进程无窗口挂起
            RequestShutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("VoicePipe 退出");
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
