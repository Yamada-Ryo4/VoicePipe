using System.Text;
using System.Windows;
using Serilog.Events;
using VoicePipe.Sinks;

namespace VoicePipe.UI;

/// <summary>
/// 独立实时日志窗口（同步无边框微明度主题与多语言）。
/// </summary>
public partial class LogConsoleWindow : Window
{
    private int _lineCount = 0;
    private const int MaxLines = 2000;

    public LogConsoleWindow()
    {
        InitializeComponent();
        string logsTitle = Application.Current?.TryFindResource("StrNavLogs") as string ?? "Live Logs";
        Title = $"VoicePipe — {logsTitle}";
        SourceInitialized += (_, _) => DwmHelper.ApplyTitleBarTheme(this, Core.AppSettings.Current.IsDarkTheme);

        var history = InMemoryLogSink.GetHistory();
        if (history.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var (text, _) in history) sb.AppendLine(text);
            LogBox.Text = sb.ToString();
            _lineCount = history.Count;
            TbStatus.Text = FormatLineCount(_lineCount);
            LogBox.CaretIndex = LogBox.Text.Length;
            LogBox.ScrollToEnd();
        }
        else
        {
            TbStatus.Text = FormatLineCount(0);
        }

        InMemoryLogSink.OnLogEmitted += OnLogEmitted;
    }

    private static string FormatLineCount(int count)
    {
        string fmt = Application.Current?.TryFindResource("StrLogLinesFormat") as string ?? "{0} lines";
        return string.Format(fmt, count);
    }

    private void OnLogEmitted(string text, LogEventLevel level)
    {
        try { Dispatcher.InvokeAsync(() => AppendLine(text)); } catch { }
    }

    private void AppendLine(string text)
    {
        LogBox.AppendText(text + "\r\n");
        _lineCount++;

        if (_lineCount > MaxLines)
        {
            var lines = LogBox.Text.Split('\n');
            int keep = MaxLines * 3 / 4;
            int skip = lines.Length - keep;
            if (skip > 0)
            {
                LogBox.Text = string.Join("\n", lines[skip..]);
                _lineCount = LogBox.Text.Length == 0 ? 0
                           : LogBox.Text.Split('\n').Length - (LogBox.Text.EndsWith("\n") ? 1 : 0);
            }
        }

        if (CbAutoScroll.IsChecked == true)
        {
            LogBox.CaretIndex = LogBox.Text.Length;
            LogBox.ScrollToEnd();
        }

        TbStatus.Text = FormatLineCount(_lineCount);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        LogBox.Clear();
        _lineCount = 0;
        TbStatus.Text = FormatLineCount(0);
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        var history = InMemoryLogSink.GetHistory();
        var all = string.Join("\r\n", history.Select(h => h.Text));
        if (string.IsNullOrEmpty(all))
        {
            TbStatus.Text = FormatLineCount(0);
            return;
        }

        int attempt = 0;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            try
            {
                Clipboard.SetDataObject(all, true);
                string copied = Application.Current?.TryFindResource("StrLogCopied") as string ?? "Copied";
                TbStatus.Text = $"{FormatLineCount(history.Count)} · {copied}";
                timer.Stop();
            }
            catch
            {
                attempt++;
                if (attempt >= 30)
                {
                    try
                    {
                        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "voicepipe_log.txt");
                        System.IO.File.WriteAllText(tmp, all);
                        TbStatus.Text = tmp;
                    }
                    catch { }
                    timer.Stop();
                }
            }
        };
        timer.Start();
    }

    private void CbTopmost_Changed(object sender, RoutedEventArgs e)
    {
        Topmost = CbTopmost.IsChecked == true;
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        InMemoryLogSink.OnLogEmitted -= OnLogEmitted;
    }
}
