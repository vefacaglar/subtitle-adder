using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace SubtitleAdder;

/// <summary>
/// The interface font as an application resource. Controls and the app's text styles read it as a theme resource, and
/// WinUI looks theme resources up again when a window's theme changes, which is how a new font reaches open windows.
/// Symbol fonts are not touched.
/// </summary>
internal static class UiFontResources
{
    private const string FontKey = "ContentControlThemeFontFamily";

    /// <summary>WinUI's font-less "system font" name (Segoe UI Variable on Windows 11).</summary>
    private const string SystemFont = "XamlAutoFontFamily";

    // WinUI's named text styles set the system font directly rather than using the control font resource.
    private static readonly string[] TextStyles =
    [
        "BaseTextBlockStyle", "HeaderTextBlockStyle", "SubheaderTextBlockStyle", "TitleTextBlockStyle",
        "SubtitleTextBlockStyle", "BodyTextBlockStyle", "CaptionTextBlockStyle", "BodyStrongTextBlockStyle",
        "BodyLargeTextBlockStyle", "BodyLargeStrongTextBlockStyle", "TitleLargeTextBlockStyle",
        "DisplayTextBlockStyle", "SectionHeaderStyle", "SecondaryTextStyle",
    ];

    public static FontFamily Create(string family) => new(string.IsNullOrWhiteSpace(family) ? SystemFont : family);

    /// <summary>Call before the first window is created.</summary>
    public static void Install(ResourceDictionary resources, FontFamily font)
    {
        resources[FontKey] = font;
        foreach (var key in TextStyles)
        {
            if (!resources.TryGetValue(key, out var resource) || resource is not Style original) continue;
            // Wrapped rather than changed: WinUI's styles are sealed, and sizes, weights and margins stay as they are.
            // Only XAML can put a theme resource into a setter.
            var style = (Style)XamlReader.Load(
                $$"""
                <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="TextBlock">
                    <Setter Property="FontFamily" Value="{ThemeResource {{FontKey}}}" />
                </Style>
                """);
            style.BasedOn = original;
            resources[key] = style;
        }
    }

    /// <summary>Changes the font everywhere, in the open windows (given by their root elements) at once.</summary>
    public static void Change(ResourceDictionary resources, FontFamily previous, FontFamily font, IEnumerable<FrameworkElement> windowRoots)
    {
        resources[FontKey] = font;
        foreach (var root in windowRoots)
        {
            var elements = SelfAndDescendants(root).ToList();
            // A part with a theme of its own (the bar over the video is always dark) does not follow its window's theme.
            foreach (var element in elements.OfType<FrameworkElement>().Where(e => e == root || e.RequestedTheme != ElementTheme.Default))
            {
                LookUpThemeResourcesAgain(element);
            }
            // Text that got the font from code (App.UiFont) rather than from the resource.
            foreach (var text in elements.OfType<TextBlock>())
            {
                if (ReferenceEquals(text.ReadLocalValue(TextBlock.FontFamilyProperty), previous)) text.FontFamily = font;
            }
        }
    }

    /// <summary>Going to the other theme and back before the next frame makes WinUI resolve theme resources again.</summary>
    private static void LookUpThemeResourcesAgain(FrameworkElement element)
    {
        var theme = element.RequestedTheme;
        element.RequestedTheme = element.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        element.RequestedTheme = theme;
    }

    private static IEnumerable<DependencyObject> SelfAndDescendants(DependencyObject element)
    {
        yield return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            foreach (var descendant in SelfAndDescendants(VisualTreeHelper.GetChild(element, i))) yield return descendant;
        }
    }
}
