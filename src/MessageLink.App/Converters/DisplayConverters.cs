using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace MessageLink.App.Converters;

public sealed class BooleanVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var visible = value is true;
        if (parameter is string text && text.Equals("Invert", StringComparison.OrdinalIgnoreCase)) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
// A reaction's Count (ReactionChip): the number beside its emoji when more than one person reacted the same way, or, with
// the parameter "Visibility", whether there is one to show.
public sealed class ReactionCountConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var count = value is int reacted ? reacted : 0;
        if (parameter is "Visibility") return count > 1 ? Visibility.Visible : Visibility.Collapsed;
        return count > 1 ? count.ToString(System.Globalization.CultureInfo.CurrentCulture) : "";
    }
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
public sealed class BooleanOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var visible = value is true;
        if (parameter is string text && text.Equals("Invert", StringComparison.OrdinalIgnoreCase)) visible = !visible;
        return visible ? 1d : 0d;
    }
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
public sealed class OutgoingAlignmentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value is true ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
public sealed class UnreadWeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value is true ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
