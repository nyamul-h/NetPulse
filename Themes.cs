using System.Windows;
using System.Windows.Media;

namespace NetPulse.App;

public static class Themes
{
    public static void Apply(bool dark)
    {
        Set("Bg", dark ? "#15171C" : "#F3F5F9");
        Set("Card", dark ? "#1E2128" : "#FFFFFF");
        Set("Line", dark ? "#2D313B" : "#DDE1EA");
        Set("Text", dark ? "#F2F4F8" : "#161A22");
        Set("Muted", dark ? "#949BAA" : "#5C6474");
        Set("Accent", dark ? "#38D5FF" : "#0077A8");
        Set("Accent2", dark ? "#78A0FF" : "#4457D6");
        Set("Hover", dark ? "#282C35" : "#EAEEF5");
    }

    static void Set(string key, string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }
}
