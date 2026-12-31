using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using SoobooFences.Helpers;

namespace SoobooFences
{
    public class PathToIconConverter : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string path)
            {
                return IconHelper.GetIcon(path);
            }
            return null;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}
