using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ClipCutter.Controls;

// All public coordinates are normalized to the image, never the surrounding letterbox.
public sealed class RegionCanvas : Control
{
    private static readonly Pen Outline = new(Brushes.White, 1.5);
    private static readonly IBrush Tint = new SolidColorBrush(Color.Parse("#337866FF"));
    private static readonly Cursor CursorArrow = new(StandardCursorType.Arrow);
    private static readonly Cursor CursorCross = new(StandardCursorType.Cross);
    private static readonly Cursor CursorMove = new(StandardCursorType.SizeAll);
    private static readonly Cursor[] CornerCursors =
    [
        new(StandardCursorType.TopLeftCorner),
        new(StandardCursorType.TopRightCorner),
        new(StandardCursorType.BottomRightCorner),
        new(StandardCursorType.BottomLeftCorner)
    ];

    private Bitmap? _frame;
    private Rect _box;
    private Point _origin;
    private Rect _before;
    private enum Gesture { None, Draw, Move }
    private Gesture _gesture;
    private Rect _image;

    public bool IsEditable { get; set; } = true;
    public event Action<Rect>? Changed;

    public void ShowFrame(Bitmap? frame)
    {
        _frame?.Dispose();
        _frame = frame;
        InvalidateVisual();
    }

    public void SelectBox(Rect rect)
    {
        _box = rect;
        InvalidateVisual();
    }

    private Rect DisplayBox => new(_image.X + _box.X * _image.Width, _image.Y + _box.Y * _image.Height,
        _box.Width * _image.Width, _box.Height * _image.Height);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (_frame == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var scale = Math.Min(Bounds.Width / _frame.Size.Width, Bounds.Height / _frame.Size.Height);
        var size = _frame.Size * scale;
        _image = new Rect((Bounds.Width - size.Width) / 2, (Bounds.Height - size.Height) / 2, size.Width, size.Height);
        context.DrawImage(_frame, _image);
        if (_box.Width <= 0 || _box.Height <= 0) return;
        var rect = DisplayBox;
        context.DrawRectangle(Tint, Outline, rect);
        foreach (var corner in Corners(rect))
            context.FillRectangle(Brushes.White, new Rect(corner.X - 4, corner.Y - 4, 8, 8));
    }

    private static Point[] Corners(Rect r) => [r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft];

    private Point Relative(Point p) => new(
        Math.Clamp((p.X - _image.X) / _image.Width, 0, 1),
        Math.Clamp((p.Y - _image.Y) / _image.Height, 0, 1));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var p = e.GetPosition(this);
        if (!IsEditable || _frame == null || _box.Width == 0 || !_image.Contains(p) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _origin = Relative(p);
        _before = _box;
        var corner = Array.FindIndex(Corners(DisplayBox), c => Math.Abs(c.X - p.X) <= 10 && Math.Abs(c.Y - p.Y) <= 10);
        _gesture = Gesture.Draw;
        if (corner >= 0) _origin = Corners(_box)[(corner + 2) % 4];
        else if (_box.Contains(_origin) && (_box.Width < 1 || _box.Height < 1))
            _gesture = Gesture.Move;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var raw = e.GetPosition(this);
        if (_gesture == Gesture.None)
        {
            UpdateHoverCursor(raw);
            return;
        }
        var p = Relative(raw);
        var rect = _gesture == Gesture.Move
            ? new Rect(Math.Clamp(_before.X + p.X - _origin.X, 0, 1 - _before.Width),
                       Math.Clamp(_before.Y + p.Y - _origin.Y, 0, 1 - _before.Height), _before.Width, _before.Height)
            : new Rect(Math.Min(_origin.X, p.X), Math.Min(_origin.Y, p.Y), Math.Abs(p.X - _origin.X), Math.Abs(p.Y - _origin.Y));
        if (rect.Width * _image.Width < 3 || rect.Height * _image.Height < 3) return;
        SelectBox(rect);
        Changed?.Invoke(rect);
    }

    private void UpdateHoverCursor(Point p)
    {
        if (!IsEditable || _frame == null || _box.Width <= 0 || !_image.Contains(p))
        {
            Cursor = CursorArrow;
            return;
        }

        var corner = Array.FindIndex(Corners(DisplayBox), c => Math.Abs(c.X - p.X) <= 10 && Math.Abs(c.Y - p.Y) <= 10);
        if (corner >= 0)
        {
            Cursor = CornerCursors[corner];
            return;
        }

        var rel = Relative(p);
        Cursor = (_box.Contains(rel) && (_box.Width < 1 || _box.Height < 1))
            ? CursorMove
            : CursorCross;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_gesture == Gesture.None)
            Cursor = CursorArrow;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_gesture != Gesture.None) e.Pointer.Capture(null);
        _gesture = Gesture.None;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _gesture = Gesture.None;
        base.OnPointerCaptureLost(e);
    }
}
