using System;
using System.Globalization;
using Microsoft.UI.Xaml.Data;

namespace ClevoKbGui
{
    /// <summary>
    /// Formats the value shown in WinUI's built-in Slider thumb tooltip. The
    /// tooltip's TextBlock binds to the Thumb's DataContext, which the flyout
    /// slider template sets to <c>{TemplateBinding Value}</c> (the default
    /// template does the same); without it the tooltip is an empty box.
    /// </summary>
    public sealed class TraySliderValueConverter : IValueConverter
    {
        public string Format { get; set; } = "{0:0}";

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            double number;
            switch (value)
            {
                case double d when !double.IsNaN(d):
                    number = d;
                    break;
                case float f when !float.IsNaN(f):
                    number = f;
                    break;
                case int i:
                    number = i;
                    break;
                default:
                    return value?.ToString() ?? "";
            }
            return string.Format(CultureInfo.CurrentCulture, Format, number);
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }
}
