using System.Windows;
using System.Windows.Input;
using NetMonitor.App.Controls;
using NetMonitor.App.Infrastructure;
using NetMonitor.Core;

namespace NetMonitor.App;

/// <summary>Small always-on-top live graph shown above the taskbar.</summary>
public partial class MiniViewer : Window
{
    private const int Seconds = 120;

    public MiniViewer()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 8;
        Top = area.Bottom - Height - 8;
        App.Live.Updated += Render;
        App.Live.Start();
        Closed += (_, _) =>
        {
            App.Live.Updated -= Render;
            App.Live.Stop();
        };
    }

    private void Render()
    {
        var samples = App.Live.Samples;
        var start = Math.Max(0, samples.Count - Seconds);
        var points = new GraphPoint[samples.Count - start];
        for (var i = start; i < samples.Count; i++)
            points[i - start] = new GraphPoint(samples[i].Time, samples[i].In, samples[i].Out);
        var end = samples.Count > 0 ? samples[^1].Time : ByteFormat.UnixNow();
        Graph.SetData(points, end - Seconds, end);
        var last = samples.Count > 0 ? samples[^1] : null;
        DownText.Text = "\u2193 " + ByteFormat.Rate(last?.In ?? 0);
        UpText.Text = "\u2191 " + ByteFormat.Rate(last?.Out ?? 0);
    }

    private void Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ((App)Application.Current).ShowMainWindow();
            return;
        }
        DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
