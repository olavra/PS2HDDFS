using System.Globalization;
using System.Windows.Data;
using Wpf.Ui.Controls;

namespace PS2DFB.UI.Converters;

/// <summary>Maps IsDirectory to a Fluent symbol (folder vs document).</summary>
[ValueConversion(typeof(bool), typeof(SymbolRegular))]
public class BoolToSymbolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? SymbolRegular.Folder24 : SymbolRegular.Document24;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
