using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AutoZapret.App;

public partial class MainWindow
{
    private const string Preferences = @"HKEY_CURRENT_USER\Software\Xinoki\AutoZapret";
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(9) };
    private bool offer;

    private void InitializeEffects()
    {
        var saved = Registry.GetValue(Preferences, "Snow", null);
        SnowOption.IsChecked = saved is 1;
        Activated += (_, _) => UpdateSnow();
        Deactivated += (_, _) => Snow.SetState(false);
        IsVisibleChanged += (_, _) => UpdateSnow();
        StateChanged += (_, _) => UpdateSnow();
        Closed += (_, _) => { Snow.SetState(false); noticeTimer.Stop(); };
        noticeTimer.Tick += (_, _) => HideNotice();
        if (saved is null) Notify("Добавить падающие снежинки?", true);
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsBenchmarkRunning) && !ViewModel.IsBenchmarkRunning)
                Notify(ViewModel.Activity, false);
        };
    }

    private void UpdateSnow() => Snow.SetState(IsVisible && IsActive && WindowState != WindowState.Minimized && SnowOption.IsChecked == true);

    private void Notify(string message, bool snow)
    {
        noticeTimer.Stop();
        offer = snow;
        NoticeText.Text = message;
        EnableSnow.Visibility = snow ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
            Notice.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        if (!snow) noticeTimer.Start();
    }

    private void HideNotice()
    {
        noticeTimer.Stop();
        offer = false;
        Notice.Visibility = Visibility.Collapsed;
    }

    private void DismissNotice(object sender, RoutedEventArgs e)
    {
        if (offer) Registry.SetValue(Preferences, "Snow", 0);
        HideNotice();
    }

    private void AcceptSnow(object sender, RoutedEventArgs e)
    {
        SnowOption.IsChecked = true;
        ChangeSnow(sender, e);
    }

    private void ChangeSnow(object sender, RoutedEventArgs e)
    {
        Registry.SetValue(Preferences, "Snow", SnowOption.IsChecked == true ? 1 : 0);
        UpdateSnow();
        if (offer) HideNotice();
    }

    private void ComparisonColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (e.Column is not DataGridTextColumn column) return;
        column.Header = ViewModel.Comparison?.Table?.Columns[e.PropertyName]?.Caption ?? e.PropertyName;
        column.Width = e.PropertyName == "Конфигурация" ? 250 : 170;
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(MarginProperty, new Thickness(10, 6, 10, 6)));
        style.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(ToolTipProperty, new System.Windows.Data.Binding(e.PropertyName)));
        column.ElementStyle = style;
    }

    private void ComparisonRow(object sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is DataRowView row && row[0].ToString()!.StartsWith("Лучшая · ", StringComparison.Ordinal))
        {
            e.Row.Background = new SolidColorBrush(Color.FromRgb(74, 55, 143));
            e.Row.Foreground = Brushes.White;
        }
        else if (e.Row.Item is DataRowView partial && partial[0].ToString()!.StartsWith("Частично · ", StringComparison.Ordinal))
        {
            e.Row.Background = new SolidColorBrush(Color.FromRgb(105, 69, 28));
            e.Row.Foreground = Brushes.White;
        }
        else
        {
            e.Row.ClearValue(Control.BackgroundProperty);
            e.Row.ClearValue(Control.ForegroundProperty);
        }
    }
}

public sealed class SnowLayer : FrameworkElement
{
    private readonly MatrixTransform[] positions = Enumerable.Range(0, 48).Select(_ => new MatrixTransform()).ToArray();
    private readonly DrawingGroup[] shapes = new DrawingGroup[5];
    private bool running;
    private TimeSpan? lastFrame;
    private double t;
    private readonly Pen ice = new(new SolidColorBrush(Color.FromArgb(145, 154, 202, 245)), 1.25);

    public SnowLayer()
    {
        ice.Freeze();
        for (var size = 2; size <= 6; size++)
        {
            var shape = new DrawingGroup();
            using (var dc = shape.Open())
            {
                for (var j = 0; j < 6; j++)
                {
                    var angle = j * Math.PI / 3;
                    var v = new Vector(Math.Cos(angle), Math.Sin(angle)) * size;
                    var center = new Point();
                    dc.DrawLine(ice, center, center + v);
                    if (size < 5) continue;
                    var side = new Vector(-v.Y, v.X) * 0.22;
                    dc.DrawLine(ice, center + v * 0.5, center + v * 0.75 + side);
                    dc.DrawLine(ice, center + v * 0.5, center + v * 0.75 - side);
                }
            }
            shape.Freeze();
            shapes[size - 2] = shape;
        }
    }

    public void SetState(bool active)
    {
        if (active != running)
        {
            running = active;
            lastFrame = null;
            if (active) CompositionTarget.Rendering += Advance;
            else CompositionTarget.Rendering -= Advance;
        }
        InvalidateVisual();
    }

    private void Advance(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (lastFrame == now) return;
        if (lastFrame is { } previous) t += Math.Clamp((now - previous).TotalSeconds, 0, 0.04);
        lastFrame = now;
        MoveFlakes();
    }

    private DrawingGroup? bank;
    private Size bankSize;

    private void BuildBank()
    {
        bankSize = RenderSize;
        bank = new DrawingGroup();
        using (var draw = bank.Open())
        {
            for (var layer = 0; layer < 2; layer++)
            {
                var shape = new StreamGeometry();
                using (var path = shape.Open())
                {
                    path.BeginFigure(new Point(0, ActualHeight), true, true);
                    for (var x = 0; x <= ActualWidth + 3; x += 3)
                    {
                        var depth = 10 - layer * 4 + 2.5 * Math.Sin(x / 58d + layer * 2)
                            + 1.4 * Math.Cos(x / 22d + layer) + 0.6 * Math.Sin(x / 9d);
                        path.LineTo(new Point(x, ActualHeight - depth), true, true);
                    }
                    path.LineTo(new Point(ActualWidth + 3, ActualHeight), true, true);
                }
                draw.DrawGeometry(new LinearGradientBrush(layer == 0 ? Colors.LightBlue : Colors.White,
                    layer == 0 ? Colors.SteelBlue : Colors.LightSkyBlue, 90), null, shape);
            }
        }
        bank.Freeze();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Window.GetWindow(this)?.FindName("SnowOption") is CheckBox { IsChecked: true })
        {
            if (bank == null || bankSize != RenderSize) BuildBank();
            dc.DrawDrawing(bank!);
        }
        if (!running) return;
        MoveFlakes();
        for (var i = 0; i < positions.Length; i++)
        {
            dc.PushTransform(positions[i]);
            dc.DrawDrawing(shapes[i % shapes.Length]);
            dc.Pop();
        }
    }

    private void MoveFlakes()
    {
        for (var i = 0; i < 48; i++)
        {
            var size = 2 + i % 5;
            var x = i * 0.618034 % 1 * ActualWidth + 18 * Math.Sin(t * 0.72 + i);
            var y = (i * 0.414214 % 1 * ActualHeight + t * (14 + size * 5)) % (ActualHeight + 16) - 8;
            var matrix = Matrix.Identity;
            matrix.Rotate((i + t * 0.25) * 180 / Math.PI);
            matrix.Translate(x, y);
            positions[i].Matrix = matrix;
        }
    }
}
