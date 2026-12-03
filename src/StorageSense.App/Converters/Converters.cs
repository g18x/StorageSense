using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using StorageSense.Core;

namespace StorageSense.App.Converters;

public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null) return "—";
        try
        {
            var bytes = System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return Format.Bytes(bytes);
        }
        catch
        {
            return "—";
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BytesPerSecondConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            var bytes = System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return Format.Bytes(bytes) + "/s";
        }
        catch
        {
            return "—";
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class PercentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            var fraction = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (double.IsNaN(fraction) || double.IsInfinity(fraction)) return "0%";
            var digits = parameter is string s && int.TryParse(s, out var parsed) ? parsed : 0;
            return (fraction * 100).ToString("F" + digits, CultureInfo.InvariantCulture) + "%";
        }
        catch
        {
            return "0%";
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class PercentValueConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            var fraction = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (double.IsNaN(fraction) || double.IsInfinity(fraction)) return 0d;
            return Math.Clamp(fraction * 100, 0, 100);
        }
        catch
        {
            return 0d;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BoolVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

public sealed class InverseBoolVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Collapsed;
}

public sealed class NullVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is null ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class NonZeroVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            return System.Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch
        {
            return Visibility.Collapsed;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class EmptyStringVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            _ => true
        };
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public static class BrushLookup
{
    private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static Brush Theme(string key)
    {
        var resource = Application.Current?.TryFindResource("Brush." + key);
        return resource as Brush ?? Brushes.Gray;
    }

    public static Brush FromHex(string hex)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(hex, out var cached)) return cached;
            try
            {
                var color = (Color)ColorConverter.ConvertFromString(hex)!;
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                Cache[hex] = brush;
                return brush;
            }
            catch
            {
                return Brushes.Gray;
            }
        }
    }
}

public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => BrushFor(value?.ToString() ?? "");

    public static Brush BrushFor(string status)
    {
        if (status.StartsWith("Extracted", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Removed", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Completed", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Ready", StringComparison.OrdinalIgnoreCase))
            return BrushLookup.Theme("Success");
        if (status.StartsWith("Partial", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Password", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Extracting", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Awaiting", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Detected", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Verifying", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Watching", StringComparison.OrdinalIgnoreCase))
            return BrushLookup.Theme("Warning");
        if (status.StartsWith("Modified", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Incomplete", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Error", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) ||
            status.StartsWith("Unverifiable", StringComparison.OrdinalIgnoreCase))
            return BrushLookup.Theme("Danger");
        return BrushLookup.Theme("TextMuted");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class CategoryBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is FileCategory category) return BrushLookup.FromHex(FileCategories.Accent(category));
        return BrushLookup.Theme("TextMuted");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class FileGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => GlyphFor(value?.ToString() ?? "");

    public static string GlyphFor(string extension)
    {
        extension = extension?.ToLowerInvariant() ?? "";
        return extension switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".heic" or ".tif" or ".tiff" => "\uEB9F",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" => "\uE714",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" => "\uE8D6",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".cab" or ".iso" => "\uE7B8",
            ".pdf" or ".doc" or ".docx" or ".txt" or ".md" or ".rtf" => "\uE8A5",
            ".exe" or ".msi" or ".msix" or ".appx" => "\uE7FC",
            ".cs" or ".js" or ".ts" or ".py" or ".json" or ".xml" or ".html" or ".css" or ".sql" => "\uE943",
            _ => "\uE7C3"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class FileKindConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string extension || string.IsNullOrWhiteSpace(extension)) return "File";
        var ext = extension.TrimStart('.').ToUpperInvariant();
        return ext switch
        {
            "JPG" or "JPEG" => "JPEG image",
            "PNG" => "PNG image",
            "GIF" => "GIF image",
            "WEBP" => "WebP image",
            "MP4" => "MP4 video",
            "MKV" => "Matroska video",
            "MOV" => "QuickTime video",
            "MP3" => "MP3 audio",
            "WAV" => "WAV audio",
            "FLAC" => "FLAC audio",
            "ZIP" => "ZIP archive",
            "RAR" => "RAR archive",
            "7Z" => "7-Zip archive",
            "PDF" => "PDF document",
            "DOCX" => "Word document",
            "XLSX" => "Excel workbook",
            "PPTX" => "PowerPoint deck",
            "TXT" => "Text document",
            "EXE" => "Application",
            "MSI" => "Windows installer",
            "CS" => "C# source",
            "JS" => "JavaScript source",
            "PY" => "Python source",
            "JSON" => "JSON data",
            "DLL" => "Library",
            _ => ext + " file"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class CountConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try { return System.Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString("N0"); }
        catch { return "0"; }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class RelativeTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        DateTime utc;
        switch (value)
        {
            case DateTime dt:
                utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
                break;
            case DateTimeOffset dto:
                utc = dto.UtcDateTime;
                break;
            case long unix when unix > 0:
                utc = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                break;
            default:
                return "—";
        }
        var delta = DateTime.UtcNow - utc;
        if (delta.TotalSeconds < 45) return "just now";
        if (delta.TotalMinutes < 60) return $"{Math.Max(1, (int)delta.TotalMinutes)}m ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours}h ago";
        if (delta.TotalDays < 2) return "yesterday";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays}d ago";
        return utc.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class StateLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var raw = value?.ToString() ?? "";
        if (Enum.TryParse<RecoveryState>(raw, true, out var state))
        {
            return state switch
            {
                RecoveryState.AwaitingConfirmation => "Awaiting approval",
                RecoveryState.Extracting => "Extracting",
                RecoveryState.Verifying => "Verifying",
                RecoveryState.Detected => "Detected",
                RecoveryState.Ready => "Ready",
                RecoveryState.Skipped => "Skipped",
                _ => state.ToString()
            };
        }
        return raw;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class RecoveryStateBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is RecoveryState state) return ForState(state);
        if (Enum.TryParse<RecoveryState>(value?.ToString(), true, out var parsed)) return ForState(parsed);
        return BrushLookup.Theme("TextMuted");
    }

    private static Brush ForState(RecoveryState state) => state switch
    {
        RecoveryState.Removed => BrushLookup.Theme("Success"),
        RecoveryState.AwaitingConfirmation => BrushLookup.Theme("Warning"),
        RecoveryState.Verifying or RecoveryState.Extracting => BrushLookup.Theme("Secondary"),
        RecoveryState.Failed => BrushLookup.Theme("Danger"),
        RecoveryState.Ready or RecoveryState.Completed => BrushLookup.Theme("Success"),
        _ => BrushLookup.Theme("TextSecondary")
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
