using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace Dn2Cpp.Runtime;

// A saved default writer always targets its original PAL stream. The current
// writers are ordinary synchronized TextWriters, including after restoration.
internal sealed class Dn2CppConsoleWriter : TextWriter
{
    private readonly bool _error;
    private static TextWriter? s_out;
    private static TextWriter? s_error;

    private Dn2CppConsoleWriter(bool error) => _error = error;

    // Hold the type monitor only while publishing or fetching a writer.
    // User callbacks run under the writer's own lock.
    internal static TextWriter Out
    {
        [MethodImpl(MethodImplOptions.Synchronized)]
        get => s_out ??= TextWriter.Synchronized(new Dn2CppConsoleWriter(error: false));
    }

    internal static TextWriter Error
    {
        [MethodImpl(MethodImplOptions.Synchronized)]
        get => s_error ??= TextWriter.Synchronized(new Dn2CppConsoleWriter(error: true));
    }

    private static TextWriter Synchronize(TextWriter writer) =>
        writer == TextWriter.Null ? writer : TextWriter.Synchronized(writer);

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal static void SetOut(TextWriter newOut)
    {
        ArgumentNullException.ThrowIfNull(newOut);
        s_out = Synchronize(newOut);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal static void SetError(TextWriter newError)
    {
        ArgumentNullException.ThrowIfNull(newError);
        s_error = Synchronize(newError);
    }

    // Console selects the two-object overload for a null params array.
    internal static void WriteFormat(string format, object?[]? args)
    {
        if (args is null)
            Out.Write(format, null, null);
        else
            Out.Write(format, args);
    }

    internal static void WriteLineFormat(string format, object?[]? args)
    {
        if (args is null)
            Out.WriteLine(format, null, null);
        else
            Out.WriteLine(format, args);
    }

    // The Console.WriteLine overloads the interpreter binds, for an image whose
    // compiled calls go through the current writer.
    internal static void InterpretedWriteLine(string? value) => Out.WriteLine(value);
    internal static void InterpretedWriteLine() => Out.WriteLine();
    internal static void InterpretedWriteLine(int value) => Out.WriteLine(value);
    internal static void InterpretedWriteLine(long value) => Out.WriteLine(value);
    internal static void InterpretedWriteLine(double value) => Out.WriteLine(value);
    internal static void InterpretedWriteLine(bool value) => Out.WriteLine(value);

    public override Encoding Encoding => Encoding.UTF8;
    public override void Flush() => ConsoleRuntime.Flush();
    public override void Write(char value) => Write(value.ToString());
    public override void Write(string? value) => ConsoleRuntime.Write(_error, value);
    public override void Write(ReadOnlySpan<char> buffer) => Write(buffer.ToString());

    public override void Write(char[] buffer, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (buffer.Length - index < count)
            throw new ArgumentException("Offset and length were out of bounds for the array or count is greater "
                + "than the number of elements from index to the end of the source collection.");
        Write(new string(buffer, index, count));
    }

    public override void WriteLine(string? value)
    {
        // Keep the default line under the PAL's shared stdout/stderr lock.
        if (NewLine == Environment.NewLine)
            ConsoleRuntime.WriteLine(_error, value);
        else
        {
            Write(value);
            Write(NewLine);
        }
    }
}

/// <summary>Native console operations intercepted by the transpiler.</summary>
internal static class ConsoleRuntime
{
    public static void Flush() =>
        throw new NotSupportedException("ConsoleRuntime.Flush is a dn2cpp intrinsic");

    public static void Write(bool error, string? value) =>
        throw new NotSupportedException("ConsoleRuntime.Write is a dn2cpp intrinsic");

    public static void WriteLine(bool error, string? value) =>
        throw new NotSupportedException("ConsoleRuntime.WriteLine is a dn2cpp intrinsic");

    public static IntPtr OpenStandardHandle(int stream) =>
        throw new NotSupportedException("ConsoleRuntime.OpenStandardHandle is a dn2cpp intrinsic");

    public static void CloseStandardHandle(IntPtr handle) =>
        throw new NotSupportedException("ConsoleRuntime.CloseStandardHandle is a dn2cpp intrinsic");

    public static bool StandardHandleOwned() =>
        throw new NotSupportedException("ConsoleRuntime.StandardHandleOwned is a dn2cpp intrinsic");

    public static int ReadStandardHandle(IntPtr handle, Span<byte> buffer) =>
        throw new NotSupportedException("ConsoleRuntime.ReadStandardHandle is a dn2cpp intrinsic");

    public static void WriteStandardHandle(IntPtr handle, ReadOnlySpan<byte> buffer) =>
        throw new NotSupportedException("ConsoleRuntime.WriteStandardHandle is a dn2cpp intrinsic");
}
