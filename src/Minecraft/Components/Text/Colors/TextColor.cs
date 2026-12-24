using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Globalization;
using System.Linq;

namespace Void.Minecraft.Components.Text.Colors;

/// <summary>Represents an RGB color used by a Minecraft text component.</summary>
/// <param name="Red">The red channel.</param>
/// <param name="Green">The green channel.</param>
/// <param name="Blue">The blue channel.</param>
public record TextColor(byte Red, byte Green, byte Blue)
{
    private static readonly Dictionary<(byte, byte, byte), string> _map = new()
    {
        [(0x00, 0x00, 0x00)] = "black",
        [(0x00, 0x00, 0xAA)] = "dark_blue",
        [(0x00, 0xAA, 0x00)] = "dark_green",
        [(0x00, 0xAA, 0xAA)] = "dark_aqua",
        [(0xAA, 0x00, 0x00)] = "dark_red",
        [(0xAA, 0x00, 0xAA)] = "dark_purple",
        [(0xFF, 0xAA, 0x00)] = "gold",
        [(0xAA, 0xAA, 0xAA)] = "gray",
        [(0x55, 0x55, 0x55)] = "dark_gray",
        [(0x55, 0x55, 0xFF)] = "blue",
        [(0x55, 0xFF, 0x55)] = "green",
        [(0x55, 0xFF, 0xFF)] = "aqua",
        [(0xFF, 0x55, 0x55)] = "red",
        [(0xFF, 0x55, 0xFF)] = "light_purple",
        [(0xFF, 0xFF, 0x55)] = "yellow",
        [(0xFF, 0xFF, 0xFF)] = "white"
    };

    /// <summary>Gets the Minecraft color name, or an uppercase <c>#RRGGBB</c> value for an unnamed color.</summary>
    public string Name => _map.TryGetValue((Red, Green, Blue), out var name) ? name : $"#{Red:X2}{Green:X2}{Blue:X2}";

    /// <summary>Creates a color from an RGB tuple.</summary>
    /// <param name="color">The RGB channels.</param>
    /// <returns>A color containing the supplied channels.</returns>
    public static implicit operator TextColor((byte Red, byte Green, byte Blue) color) => new(color.Red, color.Green, color.Blue);
    /// <summary>Creates a text color from a drawing color, discarding its alpha channel.</summary>
    /// <param name="color">The drawing color.</param>
    /// <returns>The corresponding RGB text color.</returns>
    public static implicit operator TextColor(Color color) => new(color.R, color.G, color.B);
    /// <summary>Parses a named or hexadecimal text color.</summary>
    /// <param name="color">A Minecraft color name or <c>#RRGGBB</c> value.</param>
    /// <returns>The parsed color.</returns>
    /// <exception cref="ArgumentException"><paramref name="color"/> is not a recognized name or valid hexadecimal color.</exception>
    public static implicit operator TextColor(string color) => FromString(color);
    /// <summary>Converts a text color to an opaque drawing color.</summary>
    /// <param name="color">The text color.</param>
    /// <returns>The corresponding drawing color.</returns>
    public static implicit operator Color(TextColor color) => Color.FromArgb(color.Red, color.Green, color.Blue);
    /// <summary>Converts a text color to its canonical identifier.</summary>
    /// <param name="color">The text color.</param>
    /// <returns>The value of <see cref="Name"/>.</returns>
    public static implicit operator string(TextColor color) => color.Name;

    /// <summary>Finds the nearest color in the sixteen-color legacy Minecraft palette.</summary>
    /// <returns>The closest legacy color according to hue, saturation, and brightness distance.</returns>
    public TextColor Downsample()
    {
        var matchedDistance = float.MaxValue;
        var match = FromString(_map.Values.First());

        foreach (var ((red, green, blue), name) in _map)
        {
            var potential = FromString(name);
            var distance = Distance(this, potential);

            if (distance < matchedDistance)
            {
                match = potential;
                matchedDistance = distance;
            }

            if (distance is 0)
                break;
        }

        return match;
    }

    /// <summary>Parses a Minecraft color name or hexadecimal RGB value.</summary>
    /// <param name="value">A case-insensitive Minecraft color name or a <c>#RRGGBB</c> value.</param>
    /// <returns>The parsed color.</returns>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not a recognized name or valid hexadecimal color.</exception>
    public static TextColor FromString(string value)
    {
        return TryFromString(value, out var color) ? color : throw new ArgumentException($"Invalid color string: '{value}'. Expected either a hex color (#RRGGBB) or a named color (e.g., 'red', 'blue', 'green').", nameof(value));
    }

    /// <summary>Attempts to parse a named or hexadecimal color.</summary>
    /// <param name="value">The color name or <c>#RRGGBB</c> value.</param>
    /// <param name="color">The parsed color, or <see langword="null"/> when the text is not a color.</param>
    /// <returns><see langword="true"/> when the text is a color.</returns>
    public static bool TryFromString(string value, [NotNullWhen(true)] out TextColor? color)
    {
        color = null;

        var span = value.AsSpan();
        if (span.Length == 7 && span[0] == '#')
        {
            if (byte.TryParse(span[1..3], NumberStyles.HexNumber, null, out var red) && byte.TryParse(span[3..5], NumberStyles.HexNumber, null, out var green) && byte.TryParse(span[5..7], NumberStyles.HexNumber, null, out var blue))
                color = (red, green, blue);
        }
        else
        {
            foreach (var (rgb, name) in _map)
            {
                if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
                    color = rgb;
            }
        }

        return color is not null;
    }

    /// <summary>
    /// Returns the canonical color identifier for this value.
    /// </summary>
    /// <remarks>
    /// Named Minecraft colors return their registered identifier, such as <c>red</c> or <c>dark_blue</c>.
    /// Unmapped colors return a hexadecimal RGB string in <c>#RRGGBB</c> format.
    /// </remarks>
    public override string ToString() => Name;

    private static float Distance(Color left, Color right)
    {
        var leftHue = left.GetHue() / 360f;
        var rightHue = right.GetHue() / 360f;

        var hueDiff = Math.Abs(leftHue - rightHue);
        var weightedHueDiff = 3 * Math.Min(hueDiff, 1f - hueDiff);

        var saturationDiff = left.GetSaturation() - right.GetSaturation();
        var brightnessDiff = left.GetBrightness() - right.GetBrightness();

        return weightedHueDiff * weightedHueDiff + saturationDiff * saturationDiff + brightnessDiff * brightnessDiff;
    }
}
