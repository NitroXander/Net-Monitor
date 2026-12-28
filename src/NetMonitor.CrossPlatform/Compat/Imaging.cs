using System.Runtime.InteropServices;

namespace System.Windows.Media.Imaging
{

public enum BitmapCacheOption { Default, OnDemand, OnLoad, None }
public enum BitmapCreateOptions { None = 0, PreservePixelFormat = 1, DelayCreation = 2, IgnoreColorProfile = 4, IgnoreImageCache = 8 }

public abstract class BitmapSource : ImageSource
{
    internal Avalonia.Media.Imaging.Bitmap? Bitmap;
    public override double Width => Bitmap?.PixelSize.Width ?? 0;
    public override double Height => Bitmap?.PixelSize.Height ?? 0;
    public int PixelWidth => Bitmap?.PixelSize.Width ?? 0;
    public int PixelHeight => Bitmap?.PixelSize.Height ?? 0;
    internal override Avalonia.Media.IImage? ToAvalonia() => Bitmap;

    internal static Avalonia.Media.Imaging.Bitmap Decode(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var data = ms.ToArray();
        if (data.Length >= 6 && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0)
            return DecodeIcon(data);
        return new Avalonia.Media.Imaging.Bitmap(new MemoryStream(data));
    }

    private static Avalonia.Media.Imaging.Bitmap DecodeIcon(byte[] data)
    {
        int count = BitConverter.ToUInt16(data, 4);
        int best = -1, bestSize = -1;
        for (int i = 0; i < count; i++)
        {
            int o = 6 + i * 16;
            if (o + 16 > data.Length) break;
            int w = data[o] == 0 ? 256 : data[o];
            int h = data[o + 1] == 0 ? 256 : data[o + 1];
            int bpp = BitConverter.ToUInt16(data, o + 6);
            int score = w * h * 64 + bpp;
            if (score > bestSize) { bestSize = score; best = o; }
        }
        if (best < 0) throw new InvalidDataException("Invalid icon.");
        int length = BitConverter.ToInt32(data, best + 8);
        int offset = BitConverter.ToInt32(data, best + 12);
        if (length >= 8 && data[offset] == 0x89 && data[offset + 1] == 0x50)
            return new Avalonia.Media.Imaging.Bitmap(new MemoryStream(data, offset, length));

        int header = BitConverter.ToInt32(data, offset);
        int width = BitConverter.ToInt32(data, offset + 4);
        int height = Math.Abs(BitConverter.ToInt32(data, offset + 8)) / 2;
        int bits = BitConverter.ToUInt16(data, offset + 14);
        int colorsUsed = BitConverter.ToInt32(data, offset + 32);
        int paletteCount = bits <= 8 ? (colorsUsed == 0 ? 1 << bits : colorsUsed) : 0;
        int palette = offset + header;
        int pixels = palette + paletteCount * 4;
        int stride = ((width * bits + 31) / 32) * 4;
        int maskStride = ((width + 31) / 32) * 4;
        int mask = pixels + stride * height;
        var output = new byte[width * height * 4];
        bool anyAlpha = false;
        for (int y = 0; y < height; y++)
        {
            int srcY = height - 1 - y;
            for (int x = 0; x < width; x++)
            {
                int d = (y * width + x) * 4;
                int row = pixels + srcY * stride;
                if (bits == 32 || bits == 24)
                {
                    int s = row + x * (bits / 8);
                    output[d] = data[s]; output[d + 1] = data[s + 1]; output[d + 2] = data[s + 2];
                    output[d + 3] = bits == 32 ? data[s + 3] : (byte)255;
                    if (bits == 32 && data[s + 3] != 0) anyAlpha = true;
                }
                else if (bits is 1 or 4 or 8)
                {
                    int bit = x * bits;
                    int index = (data[row + bit / 8] >> (8 - bits - bit % 8)) & ((1 << bits) - 1);
                    int p = palette + index * 4;
                    output[d] = data[p]; output[d + 1] = data[p + 1]; output[d + 2] = data[p + 2]; output[d + 3] = 255;
                }
            }
        }
        if (bits != 32 || !anyAlpha)
        {
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int m = mask + (height - 1 - y) * maskStride + x / 8;
                    bool transparent = m < offset + length && (data[m] & (0x80 >> (x % 8))) != 0;
                    output[(y * width + x) * 4 + 3] = transparent ? (byte)0 : (byte)255;
                }
        }
        var handle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            return new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Unpremul, handle.AddrOfPinnedObject(),
                new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96), width * 4);
        }
        finally { handle.Free(); }
    }
}

public class BitmapImage : BitmapSource
{
    private Uri? _uri;
    private Stream? _stream;
    private bool _init;
    public BitmapCacheOption CacheOption { get; set; }
    public BitmapCreateOptions CreateOptions { get; set; }
    public int DecodePixelWidth { get; set; }
    public int DecodePixelHeight { get; set; }

    public BitmapImage() { }
    public BitmapImage(Uri uri) { UriSource = uri; }

    public Uri? UriSource
    {
        get => _uri;
        set { _uri = value; if (!_init && value != null) Load(); }
    }
    public Stream? StreamSource
    {
        get => _stream;
        set { _stream = value; if (!_init && value != null) Load(); }
    }
    public void BeginInit() => _init = true;
    public void EndInit() { _init = false; Load(); }

    private void Load()
    {
        if (_stream != null) { Bitmap = Decode(_stream); return; }
        if (_uri != null) Bitmap = LoadUri(_uri.OriginalString).Bitmap;
    }

    internal static BitmapImage LoadUri(string uri)
    {
        var image = new BitmapImage();
        using var embedded = XamlLoader.OpenResource(uri);
        if (embedded != null) image.Bitmap = Decode(embedded);
        else
        {
            var path = Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.IsFile ? u.LocalPath : uri;
            using var file = File.OpenRead(path);
            image.Bitmap = Decode(file);
        }
        return image;
    }

    internal static BitmapImage FromStream(Stream stream)
    {
        var image = new BitmapImage();
        image.Bitmap = Decode(stream);
        return image;
    }
}

public sealed class BitmapFrame : BitmapSource
{
    public static BitmapFrame Create(Uri uri) => Create(uri, BitmapCreateOptions.None, BitmapCacheOption.Default);
    public static BitmapFrame Create(Uri uri, BitmapCreateOptions options, BitmapCacheOption cache) =>
        new() { Bitmap = BitmapImage.LoadUri(uri.OriginalString).Bitmap };
    public static BitmapFrame Create(Stream stream) => new() { Bitmap = Decode(stream) };
}
}

namespace System.Windows.Media.Effects
{
    public abstract class Effect
    {
        internal abstract Avalonia.Media.IEffect ToAvalonia();
    }

    public sealed class DropShadowEffect : Effect
    {
        public double BlurRadius { get; set; } = 5;
        public double ShadowDepth { get; set; } = 5;
        public double Direction { get; set; } = 315;
        public double Opacity { get; set; } = 1;
        public Color Color { get; set; } = Colors.Black;
        internal override Avalonia.Media.IEffect ToAvalonia()
        {
            double angle = Direction * Math.PI / 180;
            return new Avalonia.Media.DropShadowEffect
            {
                BlurRadius = BlurRadius,
                OffsetX = Math.Cos(angle) * ShadowDepth,
                OffsetY = -Math.Sin(angle) * ShadowDepth,
                Opacity = Opacity,
                Color = Color.Av
            };
        }
    }
}

namespace System.Windows.Media
{
    public enum BitmapScalingMode { Unspecified, Linear, LowQuality, Fant, HighQuality, NearestNeighbor }
    public static class RenderOptions
    {
        public static void SetBitmapScalingMode(DependencyObject d, BitmapScalingMode mode) { }
    }
}

namespace System.Windows.Media.Animation
{
    public enum EasingMode { EaseIn, EaseOut, EaseInOut }

    public interface IEasingFunction
    {
        double Ease(double normalizedTime);
    }

    public abstract class EasingFunctionBase : IEasingFunction
    {
        public EasingMode EasingMode { get; set; } = EasingMode.EaseIn;
        protected abstract double EaseInCore(double t);
        public double Ease(double t) => EasingMode switch
        {
            EasingMode.EaseOut => 1 - EaseInCore(1 - t),
            EasingMode.EaseInOut => t < 0.5 ? EaseInCore(t * 2) / 2 : 1 - EaseInCore((1 - t) * 2) / 2,
            _ => EaseInCore(t)
        };
    }
    public class CubicEase : EasingFunctionBase { protected override double EaseInCore(double t) => t * t * t; }
    public class QuadraticEase : EasingFunctionBase { protected override double EaseInCore(double t) => t * t; }
    public class SineEase : EasingFunctionBase { protected override double EaseInCore(double t) => 1 - Math.Cos(t * Math.PI / 2); }
    public class QuarticEase : EasingFunctionBase { protected override double EaseInCore(double t) => t * t * t * t; }

    public abstract class AnimationTimeline
    {
        public Duration Duration { get; set; }
        public TimeSpan? BeginTime { get; set; }
        public event EventHandler? Completed;
        internal abstract void Run(DependencyObject target, DependencyProperty dp);

        private static readonly Dictionary<(DependencyObject, DependencyProperty), AnimationTimeline> Running = new();

        internal static void Start(DependencyObject target, DependencyProperty dp, AnimationTimeline? animation)
        {
            if (animation == null)
            {
                Running.Remove((target, dp));
                target.Remove(dp, ValuePriority.Animation);
                return;
            }
            Running[(target, dp)] = animation;
            animation.Run(target, dp);
        }

        internal bool IsCurrent(DependencyObject target, DependencyProperty dp) =>
            Running.TryGetValue((target, dp), out var a) && ReferenceEquals(a, this);

        internal void Finish(DependencyObject target, DependencyProperty dp)
        {
            Running.Remove((target, dp));
            Completed?.Invoke(this, EventArgs.Empty);
        }
    }

    public class DoubleAnimation : AnimationTimeline
    {
        public double? From { get; set; }
        public double? To { get; set; }
        public double? By { get; set; }
        public IEasingFunction? EasingFunction { get; set; }

        public DoubleAnimation() { }
        public DoubleAnimation(double to, Duration duration) { To = to; Duration = duration; }
        public DoubleAnimation(double from, double to, Duration duration) { From = from; To = to; Duration = duration; }
        public DoubleAnimation(double to, Duration duration, FillBehavior fill) { To = to; Duration = duration; }

        internal override void Run(DependencyObject target, DependencyProperty dp)
        {
            double from = From ?? (target.GetValue(dp) is double d ? d : 0);
            double to = To ?? from + (By ?? 0);
            var start = DateTime.UtcNow + (BeginTime ?? TimeSpan.Zero);
            var duration = Duration.TimeSpan;
            target.Put(dp, ValuePriority.Animation, from);
            var timer = new Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += (_, _) =>
            {
                if (!IsCurrent(target, dp)) { timer.Stop(); return; }
                var elapsed = DateTime.UtcNow - start;
                if (elapsed < TimeSpan.Zero) return;
                double t = duration <= TimeSpan.Zero ? 1 : Math.Clamp(elapsed.TotalMilliseconds / duration.TotalMilliseconds, 0, 1);
                double eased = EasingFunction?.Ease(t) ?? t;
                target.Put(dp, ValuePriority.Animation, from + (to - from) * eased);
                if (t >= 1)
                {
                    timer.Stop();
                    Finish(target, dp);
                }
            };
            timer.Start();
        }
    }

    public enum FillBehavior { HoldEnd, Stop }
}
