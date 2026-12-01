using System;
using System.Globalization;
using System.Text;

namespace Dn2Cpp.Runtime;

internal static class StringBuilderFormat
{
    // Format away from the builder before appending. A user formatter can mutate
    // that same builder or throw before its right-aligned field is written.
    internal static void Append<T>(StringBuilder builder, T value, int alignment, string? format, IFormatProvider? provider)
    {
        var handler = new StringBuilder.AppendInterpolatedStringHandler(0, 1, builder);
        if (provider is not null && provider.GetType() != typeof(CultureInfo)
            && provider.GetFormat(typeof(ICustomFormatter)) is not null)
        {
            var formatter = (ICustomFormatter?)provider.GetFormat(typeof(ICustomFormatter));
            string? custom = formatter?.Format(format, value, provider);
            handler.AppendFormatted(custom.AsSpan(), alignment);
            return;
        }
        if (value is ISpanFormattable)
        {
            Span<char> buffer = stackalloc char[256];
            int written;
            while (!((ISpanFormattable)value).TryFormat(buffer, out written, format, provider))
                buffer = new char[checked(buffer.Length * 2)];
            handler.AppendFormatted(buffer[..written], alignment);
            return;
        }
        string? text = value is IFormattable formattable
            ? formattable.ToString(format, provider) : value?.ToString();
        handler.AppendFormatted(text.AsSpan(), alignment);
    }
}
