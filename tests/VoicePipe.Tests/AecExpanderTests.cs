using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Xunit;

namespace VoicePipe.Tests;

public class AecExpanderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AecPanelIsIndependentlyCollapsibleAndThemeAware(bool dark)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
                XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
                string source = File.ReadAllText(FindSource());
                var document = XDocument.Parse(source);
                var toggleNode = document.Descendants(p + "ToggleButton").Single(n => (string?)n.Attribute(x + "Name") == "AecDetailsToggle");
                var borderNode = toggleNode.Ancestors(p + "Border").First();
                var fragment = new XElement(borderNode);
                fragment.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);
                fragment.SetAttributeValue(XNamespace.Xmlns + "ui", "clr-namespace:VoicePipe.UI;assembly=VoicePipe");
                var panel = (Border)XamlReader.Parse(fragment.ToString());
                panel.Resources["TextPrimaryBrush"] = dark ? Brushes.WhiteSmoke : Brushes.Black;
                panel.Resources["TextSecBrush"] = dark ? Brushes.LightGray : Brushes.DimGray;
                panel.Resources["BgPanelBrush"] = dark ? Brushes.Black : Brushes.White;
                panel.Resources["BgCardBrush"] = dark ? Brushes.DarkSlateGray : Brushes.WhiteSmoke;
                panel.Resources["BorderBrush"] = Brushes.Gray;
                panel.Resources["StrEchoCancellation"] = "Echo cancellation";
                var model = new TestViewModel();
                panel.DataContext = model;
                panel.Measure(new Size(500, 600));
                panel.Arrange(new Rect(0, 0, 500, 600));
                panel.UpdateLayout();
                var toggle = Find<ToggleButton>(panel, "AecDetailsToggle");
                var details = Find<StackPanel>(panel, "AecDetailsPanel");
                toggle.ApplyTemplate();
                Assert.NotNull(toggle.Template.FindName("AecExpandTriangle", toggle));
                Pump();
                Assert.Equal(Visibility.Collapsed, details.Visibility);
                toggle.IsChecked = true;
                Pump();
                Assert.Equal(Visibility.Visible, details.Visibility);
                Assert.False(model.EchoCancellationEnabled);
                var enable = Descendants(panel).OfType<CheckBox>().Single(c => c.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == "EchoCancellationEnabled");
                enable.IsChecked = true;
                Pump();
                Assert.True(model.EchoCancellationEnabled);
                Assert.True(toggle.IsChecked);
                toggle.IsChecked = false;
                Pump();
                Assert.Equal(Visibility.Collapsed, details.Visibility);
                Assert.True(model.EchoCancellationEnabled);
                var foreground = (SolidColorBrush)toggle.Foreground;
                Assert.Equal(dark ? Colors.WhiteSmoke : Colors.Black, foreground.Color);
            }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.DataBind, new Action(() => { }));
    private static T Find<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants(root).OfType<T>().Single(e => e.Name == name);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var descendant in Descendants(child)) yield return descendant;
    }
    private static string FindSource()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "src", "VoicePipe", "UI", "MainWindow.xaml");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("MainWindow.xaml");
    }
    public class TestViewModel
    {
        public bool EchoCancellationEnabled { get; set; }
        public bool AllowAggregateAecReference { get; set; }
        public string EchoCancellationStatus => "Disabled";
        public string EchoCancellationBackend => "WebRTC AEC3";
        public object[] MonitorDevices => Array.Empty<object>();
        public object? SelectedAecReferenceDevice { get; set; }
    }
}
