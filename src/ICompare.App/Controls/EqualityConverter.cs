using System.Globalization;
using System.Windows.Data;

namespace ICompare.App.Controls;

/// <summary>True if a value equals the parameter. Turning it on makes the parameter the value, as with radio buttons.</summary>
public sealed class EqualityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Equals(value, parameter);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? parameter! : Binding.DoNothing;
}
