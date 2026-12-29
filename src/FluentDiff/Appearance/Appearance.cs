using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FluentDiff;

// Access on the UI thread. Brush identity is stable, including during dialog
// previews, so existing controls and recycled rows update in place.
internal static partial class Appearance
{
    private sealed record Options(string Scheme = "Classic", string Mode = "System", int RowHeight = 32)
    {
        public Options Normalize() => new(ThemeScheme.Find(Scheme).Id,
            Mode is "Light" or "Dark" ? Mode : "System",
            RowHeight is 26 or 40 ? RowHeight : 32);

        private static string FileName
        {
            get
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) throw new IOException("本地应用数据目录不可用。");
                return Path.Combine(local, "FluentDiff", "appearance.json");
            }
        }

        public static Options Load()
        {
            try
            {
                return JsonSerializer.Deserialize<Options>(File.ReadAllBytes(FileName))?.Normalize() ?? new();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return new();
            }
        }

        public void Save()
        {
            var path = FileName;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(this));
                File.Move(staging, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(staging)) File.Delete(staging);
            }
        }
    }

    private static readonly UISettings SystemColors = new();
    private static readonly AccessibilitySettings Accessibility = new();
    private static Options _current = Options.Load();

    public static event Action? Changed;
    public static double RowHeight => _current.RowHeight;
    public static bool HighContrast { get; private set; }
    public static bool Dark { get; private set; }
    public static ElementTheme Theme => Dark ? ElementTheme.Dark : ElementTheme.Light;

    public static SolidColorBrush Frame { get; } = new();
    public static SolidColorBrush Input { get; } = new();
    public static SolidColorBrush Header { get; } = new();
    public static SolidColorBrush Paper { get; } = new();
    public static SolidColorBrush Stripe { get; } = new();
    public static SolidColorBrush Text { get; } = new();
    public static SolidColorBrush Detail { get; } = new();
    public static SolidColorBrush Accent { get; } = new();
    public static SolidColorBrush AccentText { get; } = new();
    public static SolidColorBrush Border { get; } = new();
    public static SolidColorBrush Hover { get; } = new();
    public static SolidColorBrush Selection { get; } = new();
    public static SolidColorBrush Added { get; } = new();
    public static SolidColorBrush Removed { get; } = new();
    public static SolidColorBrush Modified { get; } = new();
    public static SolidColorBrush Error { get; } = new();

    static Appearance()
    {
        Refresh();
        var queue = DispatcherQueue.GetForCurrentThread();
        SystemColors.ColorValuesChanged += (_, _) => queue.TryEnqueue(Refresh);
        // Some unpackaged desktops have no CoreWindow for this WinRT event.
        // ColorValuesChanged still queries HighContrast on each palette change.
        try { Accessibility.HighContrastChanged += (_, _) => queue.TryEnqueue(Refresh); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private static Color Rgb(uint value) =>
        Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static Color Mix(Color a, Color b, double weight)
    {
        byte Channel(byte x, byte y) => (byte)Math.Round(x + weight * (y - x));
        return Color.FromArgb(255, Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }

    private static void Apply(Options next)
    {
        if (next == _current) return;
        _current = next;
        Refresh();
    }

    private static void Refresh()
    {
        HighContrast = Accessibility.HighContrast;
        var background = SystemColors.GetColorValue(UIColorType.Background);
        bool systemDark = (background.R * 299 + background.G * 587 + background.B * 114) < 128000;
        Dark = HighContrast || _current.Mode == "System" ? systemDark : _current.Mode == "Dark";
        if (HighContrast)
        {
            var window = SystemColors.UIElementColor(UIElementType.Window);
            var ink = SystemColors.UIElementColor(UIElementType.WindowText);
            Frame.Color = Paper.Color = Header.Color = Stripe.Color = Input.Color = window;
            Text.Color = Detail.Color = Border.Color = Added.Color = Removed.Color = Modified.Color = Error.Color = ink;
            Accent.Color = ink;
            AccentText.Color = window;
            Selection.Color = Mix(window, ink, .18);
            Hover.Color = Mix(window, ink, .08);
        }
        else
        {
            var scheme = ThemeScheme.Find(_current.Scheme);
            var set = scheme.For(Dark);
            Frame.Color = Rgb(set.Frame);
            Header.Color = Rgb(set.Header);
            Paper.Color = Rgb(set.Paper);
            Input.Color = Rgb(set.Input);
            Text.Color = Rgb(set.Text);
            Detail.Color = Rgb(set.Detail);
            Accent.Color = Rgb(set.Accent);
            AccentText.Color = Rgb(Dark ? 0x102331u : 0xFFFFFFu);
            Border.Color = Color.FromArgb(34, Text.Color.R, Text.Color.G, Text.Color.B);
            Hover.Color = Mix(Paper.Color, Accent.Color, .11);
            Selection.Color = Mix(Paper.Color, Accent.Color, .21);
            Stripe.Color = Mix(Paper.Color, Rgb(set.Alternate), scheme.Contrast / 3d);
            Added.Color = Rgb(Dark ? 0x6CDEB2u : 0x067349u);
            Removed.Color = Rgb(Dark ? 0xFF9A9Fu : 0xB33041u);
            Modified.Color = Rgb(Dark ? 0xFFCA74u : 0x925102u);
            Error.Color = Rgb(Dark ? 0xFFA1ABu : 0xAF374Au);
        }
        Changed?.Invoke();
    }
}
