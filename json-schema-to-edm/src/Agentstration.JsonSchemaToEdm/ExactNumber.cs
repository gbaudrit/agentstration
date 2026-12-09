using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Agentstration.JsonSchemaToEdm;

internal readonly record struct ExactNumber(BigInteger Unscaled, int Scale)
{
    internal static bool TryParse(JsonElement value, out ExactNumber number)
    {
        number = default;
        if (value.ValueKind != JsonValueKind.Number)
            return false;
        return TryParse(value.GetRawText(), out number);
    }

    private static bool TryParse(string literal, out ExactNumber number)
    {
        number = default;
        var exponentIndex = literal.AsSpan().IndexOfAny('e', 'E');
        var significand = exponentIndex < 0 ? literal : literal[..exponentIndex];
        var exponent = 0;
        if (exponentIndex >= 0 && !int.TryParse(literal.AsSpan(exponentIndex + 1), CultureInfo.InvariantCulture, out exponent))
            return false;
        var decimalPoint = significand.IndexOf('.');
        var digits = decimalPoint < 0 ? significand : significand.Remove(decimalPoint, 1);
        var fractionalDigits = decimalPoint < 0 ? 0 : significand.Length - decimalPoint - 1;
        if (digits.Length > 256 || !BigInteger.TryParse(digits, CultureInfo.InvariantCulture, out var coefficient))
            return false;
        if (coefficient.IsZero)
            return true;
        var scale = (long)fractionalDigits - exponent;
        while (coefficient % 10 == 0)
        {
            coefficient /= 10;
            scale--;
        }
        if (scale is < -256 or > 256)
            return false;
        number = new(coefficient, (int)scale);
        return true;
    }

    internal bool TryGetInt64(out long value)
    {
        value = 0;
        if (Scale is > 0 or < -19)
            return false;
        var integer = Unscaled * BigInteger.Pow(10, -Scale);
        if (integer < long.MinValue || integer > long.MaxValue)
            return false;
        value = (long)integer;
        return true;
    }

    internal bool IsExactDecimal(JsonElement value) =>
        value.TryGetDecimal(out var number)
        && TryParse(number.ToString(CultureInfo.InvariantCulture), out var canonical)
        && this == canonical;
}
