using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;

namespace ClipCutter.Views;

public partial class BlurWindow : Window
{
    private VideoInfo Source => (VideoInfo)DataContext!;
    private readonly List<BlurRegion> _regions = [];
    private readonly double _in, _out, _step;
    private CancellationTokenSource? _pending;
    private bool _sync;
    private int Index => Regions.SelectedIndex;
    private bool ShowingResult => Preview.IsChecked == true;
    private double Duration => Source.DurationSec;

    public BlurWindow() => InitializeComponent();

    public BlurWindow(VideoInfo source, IReadOnlyList<BlurRegion> regions, double position, double inSec, double outSec)
        : this()
    {
        DataContext = source;
        _in = inSec;
        _out = outSec;
        _step = 1 / (source.Video.Fps > 0 ? source.Video.Fps : 30);
        _regions = [.. regions];
        if (_regions.Count == 0) _regions.Add(new BlurRegion(_in, _out));
        Scrubber.Maximum = Math.Max(0, Math.Min(source.EffectiveVideoDurationSec, Duration) - _step);
        Scrubber.SmallChange = _step;
        Scrubber.Value = Math.Clamp(position, 0, Scrubber.Maximum);
        Regions.SelectionChanged += (_, _) => { if (!_sync) LoadSelected(true); };
        Start.TextChanged += (_, _) => ReadInputs();
        End.TextChanged += (_, _) => ReadInputs();
        Power.ValueChanged += (_, _) => ReadInputs();
        Opaque.IsCheckedChanged += (_, _) => ReadInputs();
        Preview.IsCheckedChanged += (_, _) => { UpdateBox(); RequestFrame(); };
        Scrubber.ValueChanged += (_, _) => RequestFrame();
        Surface.Changed += ChangeBox;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        Closed += (_, _) => { _pending?.Cancel(); Surface.ShowFrame(null); };
        Opened += (_, _) => Populate(0, false);
    }

    private static string Stamp(double seconds)
    {
        var ms = Math.Max(0, (long)Math.Round(seconds * 1000));
        return ms >= 3_600_000
            ? $"{ms / 3_600_000}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}.{ms % 1000:000}"
            : $"{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}";
    }

    private string Label(int i) => $"{i + 1}   {Stamp(_regions[i].StartSec)} — {Stamp(_regions[i].EndSec)}";

    private void Populate(int index, bool seek)
    {
        _sync = true;
        Regions.Items.Clear();
        for (int i = 0; i < _regions.Count; i++)
            Regions.Items.Add(new ComboBoxItem { Content = Label(i) });
        Regions.SelectedIndex = index;
        _sync = false;
        LoadSelected(seek);
    }

    private void LoadSelected(bool seek)
    {
        _sync = true;
        Details.IsVisible = Index >= 0;
        InvalidTime.IsVisible = false;
        Regions.IsEnabled = ApplyButton.IsEnabled = true;
        if (Index >= 0)
        {
            var r = _regions[Index];
            Start.Text = Stamp(r.StartSec);
            End.Text = Stamp(r.EndSec);
            Power.Value = r.Strength;
            Opaque.IsChecked = r.Opaque;
            if (seek) Scrubber.Value = r.StartSec;
        }
        _sync = false;
        UpdateBox();
        RequestFrame();
    }

    private void ReadInputs()
    {
        if (_sync || Index < 0) return;
        bool valid = Timecode.TryParse(Start.Text, out var from);
        valid &= Timecode.TryParse(End.Text, out var to);
        valid &= from >= 0 && from < to && from < Duration && to <= Duration + 0.0015;
        InvalidTime.IsVisible = !valid;
        Regions.IsEnabled = ApplyButton.IsEnabled = valid;
        if (!valid) return;
        var old = _regions[Index];
        var updated = old with
        {
            StartSec = Start.Text == Stamp(old.StartSec) ? old.StartSec : from,
            EndSec = End.Text == Stamp(old.EndSec) ? old.EndSec : Math.Min(to, Duration),
            Strength = (int)Math.Round(Power.Value), Opaque = Opaque.IsChecked == true
        };
        _regions[Index] = updated;
        if (Regions.Items[Index] is ComboBoxItem item) item.Content = Label(Index);
        UpdateBox();
        if (ShowingResult && old != updated) RequestFrame();
    }

    private void UpdateBox()
    {
        Surface.IsEditable = !ShowingResult && Index >= 0;
        Hint.Text = Index < 0 ? "Добавьте область или нажмите «Применить», чтобы убрать все эффекты."
            : ShowingResult ? "Показаны все активные эффекты. Выключите «Показать результат», чтобы изменить рамку."
            : "Протяните мышью по кадру. Тяните за центр, чтобы переместить рамку, или за угол, чтобы изменить размер.";
        if (Index < 0) { Surface.SelectBox(default); return; }
        var r = _regions[Index];
        Power.IsEnabled = !r.Opaque;
        PowerLabel.Text = $"Сила размытия  ·  {r.Strength}";
        Geometry.Text = r.IsFullFrame ? "Весь экран" :
            $"X {r.X:P1}   Y {r.Y:P1}    ·    {r.Width:P1} × {r.Height:P1}";
        Surface.SelectBox(ShowingResult ? default : new Rect(r.X, r.Y, r.Width, r.Height));
    }

    private void ChangeBox(Rect rect)
    {
        if (Index < 0 || ShowingResult) return;
        _regions[Index] = _regions[Index] with { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height };
        UpdateBox();
    }

    private async void RequestFrame()
    {
        if (_sync) return;
        _pending?.Cancel();
        using var request = new CancellationTokenSource();
        _pending = request;
        var sec = Scrubber.Value;
        Clock.Text = Stamp(sec);
        FrameStatus.Text = "Обновление кадра…";
        try
        {
            await Task.Delay(90, request.Token);
            var effects = ShowingResult ? _regions.ToArray() : Array.Empty<BlurRegion>();
            var bytes = await BlurPreview.ReadFrameAsync(Source, sec, effects, request.Token);
            if (request.IsCancellationRequested) return;
            using var stream = new MemoryStream(bytes);
            Surface.ShowFrame(new Bitmap(stream));
            FrameStatus.Text = ShowingResult
                ? "Результат · показаны активные эффекты на текущем кадре"
                : "Исходник · редактирование рамки (включите «Показать результат» для проверки размытия)";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                FrameStatus.Text = "Кадр недоступен. Попробуйте другую позицию или проверьте FFmpeg.";
                AppLogger.Warn("Blur", "Preview failed", ex);
            }
        }
        finally { if (_pending == request) _pending = null; }
    }

    private void Add(object? sender, RoutedEventArgs e)
    {
        if (!ApplyButton.IsEnabled) return;
        Preview.IsChecked = false;
        _regions.Add(new BlurRegion(_in, _out));
        Populate(_regions.Count - 1, false);
    }

    private void Remove(object? sender, RoutedEventArgs e)
    {
        int i = Index;
        if (i < 0) return;
        _regions.RemoveAt(i);
        Populate(Math.Min(i, _regions.Count - 1), false);
    }

    private void FullFrame(object? sender, RoutedEventArgs e)
    {
        Preview.IsChecked = false;
        ChangeBox(new Rect(0, 0, 1, 1));
    }

    private void SetRange(double start, double end)
    {
        _regions[Index] = _regions[Index] with { StartSec = start, EndSec = end };
        Populate(Index, false);
    }

    private void UseStart(object? sender, RoutedEventArgs e) => Start.Text = Stamp(Math.Floor(Scrubber.Value * 1000) / 1000);
    private void UseEnd(object? sender, RoutedEventArgs e) =>
        End.Text = Scrubber.Value >= Scrubber.Maximum - 0.0001
            ? Stamp(Duration)
            : Stamp(Math.Ceiling(Scrubber.Value * 1000) / 1000);
    private void UseSelection(object? sender, RoutedEventArgs e) => SetRange(_in, _out);
    private void UseVideo(object? sender, RoutedEventArgs e) => SetRange(0, Duration);
    private void Back(object? sender, RoutedEventArgs e) => Scrubber.Value = Math.Max(0, Scrubber.Value - _step);
    private void Next(object? sender, RoutedEventArgs e) => Scrubber.Value = Math.Min(Scrubber.Maximum, Scrubber.Value + _step);
    private void GoToStart(object? sender, RoutedEventArgs e)
    {
        if (Index >= 0) Scrubber.Value = Math.Clamp(_regions[Index].StartSec, 0, Scrubber.Maximum);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (FocusManager?.GetFocusedElement() is TextBox)
            return;

        if (e.Key == Key.Left)
        {
            Scrubber.Value = Math.Max(0, Scrubber.Value - (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1.0 : _step));
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            Scrubber.Value = Math.Min(Scrubber.Maximum, Scrubber.Value + (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1.0 : _step));
            e.Handled = true;
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
    private void Apply(object? sender, RoutedEventArgs e)
    {
        ReadInputs();
        if (ApplyButton.IsEnabled) Close(_regions.ToArray());
    }
}
