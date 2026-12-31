using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace SoobooFences.Models
{
    public class FenceTheme : INotifyPropertyChanged
    {
        private string _titleForeground = "#FFFFFFFF";
        public string TitleForeground
        {
            get => _titleForeground;
            set => SetField(ref _titleForeground, value);
        }

        private string _titleBackground = "#2D2D2D";
        public string TitleBackground
        {
            get => _titleBackground;
            set => SetField(ref _titleBackground, value);
        }

        private double _titleBackgroundOpacity = 0.80;
        public double TitleBackgroundOpacity
        {
            get => _titleBackgroundOpacity;
            set => SetField(ref _titleBackgroundOpacity, Math.Clamp(value, 0, 1));
        }

        private int _borderThickness = 2;
        public int BorderThickness
        {
            get => _borderThickness;
            set => SetField(ref _borderThickness, Math.Clamp(value, 1, 8));
        }

        private string _borderColor = "#3C7EBB";
        public string BorderColor
        {
            get => _borderColor;
            set => SetField(ref _borderColor, value);
        }

        private double _borderOpacity = 1.0;
        public double BorderOpacity
        {
            get => _borderOpacity;
            set => SetField(ref _borderOpacity, Math.Clamp(value, 0, 1));
        }

        private string _fenceBackground = "#000000";
        public string FenceBackground
        {
            get => _fenceBackground;
            set => SetField(ref _fenceBackground, value);
        }

        private double _fenceBackgroundOpacity = 0.66;
        public double FenceBackgroundOpacity
        {
            get => _fenceBackgroundOpacity;
            set => SetField(ref _fenceBackgroundOpacity, Math.Clamp(value, 0, 1));
        }

        private int _borderCornerRadius = 6;
        public int BorderCornerRadius
        {
            get => _borderCornerRadius;
            set => SetField(ref _borderCornerRadius, Math.Clamp(value, 0, 20));
        }

        public FenceTheme Clone() => new FenceTheme
        {
            TitleForeground = TitleForeground,
            TitleBackground = TitleBackground,
            TitleBackgroundOpacity = TitleBackgroundOpacity,
            BorderThickness = BorderThickness,
            BorderColor = BorderColor,
            BorderOpacity = BorderOpacity,
            FenceBackground = FenceBackground,
            FenceBackgroundOpacity = FenceBackgroundOpacity,
            BorderCornerRadius = BorderCornerRadius
        };

        public bool EqualsTheme(FenceTheme? other)
        {
            if (other == null) return false;
            return TitleForeground == other.TitleForeground
                && TitleBackground == other.TitleBackground
                && Math.Abs(TitleBackgroundOpacity - other.TitleBackgroundOpacity) < 0.001
                && BorderThickness == other.BorderThickness
                && BorderColor == other.BorderColor
                && Math.Abs(BorderOpacity - other.BorderOpacity) < 0.001
                && FenceBackground == other.FenceBackground
                && Math.Abs(FenceBackgroundOpacity - other.FenceBackgroundOpacity) < 0.001
                && BorderCornerRadius == other.BorderCornerRadius;
        }

        public static Brush MakeBrush(string hex, double opacity)
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                c.A = (byte)Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }
            catch
            {
                var fallback = new SolidColorBrush(Colors.Transparent);
                fallback.Freeze();
                return fallback;
            }
        }

        public static Color ParseColor(string hex, Color fallback)
        {
            try { return (Color)ColorConverter.ConvertFromString(hex); }
            catch { return fallback; }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
