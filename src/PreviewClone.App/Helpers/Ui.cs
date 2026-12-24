using Microsoft.UI.Xaml;

namespace PreviewClone.App.Helpers;

/// <summary>Static helpers used from <c>x:Bind</c> function bindings in the shell XAML.</summary>
public static class Ui
{
    /// <summary>Returns <see cref="Visibility.Visible"/> when <paramref name="value"/> is <see langword="true"/>.</summary>
    /// <param name="value">The flag.</param>
    /// <returns>The visibility.</returns>
    public static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Returns <see cref="Visibility.Visible"/> when <paramref name="value"/> is <see langword="false"/>.</summary>
    /// <param name="value">The flag.</param>
    /// <returns>The visibility.</returns>
    public static Visibility Collapsed(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Negates a flag.</summary>
    /// <param name="value">The flag.</param>
    /// <returns>The negation.</returns>
    public static bool Not(bool value) => !value;

    /// <summary>Returns a left margin of <paramref name="left"/> DIPs.</summary>
    /// <param name="left">The indentation.</param>
    /// <returns>The thickness.</returns>
    public static Thickness Indent(double left) => new(left, 0, 0, 0);

    /// <summary>Returns 90 when expanded, else 0 (disclosure chevron rotation).</summary>
    /// <param name="expanded">Whether the row is expanded.</param>
    /// <returns>The angle in degrees.</returns>
    public static double ChevronAngle(bool expanded) => expanded ? 90 : 0;

    /// <summary>Returns 1 when <paramref name="value"/> is true, otherwise 0 (opacity toggle that keeps layout).</summary>
    /// <param name="value">The flag.</param>
    /// <returns>The opacity.</returns>
    public static double Opaque(bool value) => value ? 1 : 0;
}
