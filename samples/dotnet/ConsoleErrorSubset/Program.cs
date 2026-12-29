using System;
using System.Globalization;
using System.IO;
using System.Text;

public static class Program
{
    // A base-typed parameter forces the same virtual dispatch as a spilled receiver.
    private static void WriteErrVia(TextWriter w, int code, string label)
    {
        w.WriteLine($"E:interp line code={code} label={label}"); // callvirt WriteLine(string)
        w.Write($"E:interp write code={code}|");                 // callvirt Write(string)
        w.WriteLine();                                           // callvirt WriteLine()
    }

    public static int Main()
    {
        // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        // stdout: Console.WriteLine / Console.Write keep going to stdout.
        Console.WriteLine("STDOUT: via Console.WriteLine");
        Console.Write("STDOUT: ");
        Console.WriteLine("via Console.Write+WriteLine");

        // stderr: every overload reached through the modeled TextWriter.
        Console.Error.Write("E:write-no-newline|");   // Write(string), no newline
        Console.Error.WriteLine("E:writeline-string"); // WriteLine(string)
        Console.Error.WriteLine();                      // WriteLine -> bare newline
        Console.Error.WriteLine((string)null);          // null string -> just a newline
        Console.Error.Write((string)null);              // null string -> nothing
        Console.Error.WriteLine(42);                    // int
        Console.Error.WriteLine(-7);                    // negative int
        Console.Error.WriteLine(9000000000L);           // long (> int range)
        Console.Error.WriteLine(true);                  // bool -> True
        Console.Error.WriteLine(false);                 // bool -> False
        Console.Error.Write('X');                       // char (no newline)
        Console.Error.WriteLine();                      // close the char line
        Console.Error.WriteLine(3.5);                   // double
        Console.Error.WriteLine("café-é (utf-8)");      // multibyte UTF-8
        Console.Error.WriteLine((object)123);           // object -> ToString

        int code = 7;
        string label = "spill";
        WriteErrVia(Console.Error, code, label);
        Console.Error.WriteLine($"E:interp fluent code={code}");
        Console.WriteLine($"STDOUT: interp contrast code={code}");

        Console.Error.WriteLine("E:last");
        RedirectWriters();
        Console.Out.Flush();
        try { Console.WriteLine(new[] { 'x' }, 1, 1); }
        catch (ArgumentException ex) { Console.WriteLine("STDOUT: slice=" + ex.GetType().Name); }
        return 0;
    }

    private sealed class LogWriter : TextWriter
    {
        public string Trace = "";
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => Trace += "char=" + value + "|";
        public override void Write(int value) => Trace += "int=" + value + "|";
        public override void WriteLine(string value) => Trace += "line=" + value + "|";
        public override void WriteLine(object value) => Trace += "object=" + value + "|";
        public override void Write(ReadOnlySpan<char> buffer) => Trace += "span=" + buffer.ToString() + "|";
        public override void Write(string format, object arg0) => Trace += format + "=" + arg0 + "|";
        public override void WriteLine(string format, object arg0, object arg1) => Trace += "pair=" + format + "|";
        public override void WriteLine(string format, params object[] args) => Trace += "array=" + args.Length + "|";
        public override void WriteLine(string format, params ReadOnlySpan<object> args) => Trace += "args=" + args.Length + "|";
    }

    private static string SwitchOut(TextWriter next)
    {
        Console.SetOut(next);
        return "switch";
    }

    private static void RedirectWriters()
    {
        TextWriter output = Console.Out, error = Console.Error;
        var log = new LogWriter();
        var capture = new StringWriter { NewLine = "~" };
        try
        {
            Console.SetOut(log);
            Console.SetError(capture);
            TextWriter current = Console.Out;
            output.WriteLine("STDOUT: synced=" + (current != log && current == TextWriter.Synchronized(current))
                + "," + (Console.Error != capture && Console.Error == TextWriter.Synchronized(Console.Error)));
            try { Console.SetOut(null); }
            catch (ArgumentNullException ex) { output.WriteLine(ex.ParamName); }
            try { Console.SetError(null); }
            catch (ArgumentNullException ex) { output.WriteLine(ex.ParamName); }
            Console.Write('a');
            Console.Write(42);
            Console.WriteLine("text");
            Console.WriteLine((object)"boxed");
            Console.Write("span".AsSpan());
            Console.Write("format", 7);
            Console.WriteLine("null", (object[])null);
            Console.WriteLine("array", new object[] { 8 });
            Console.WriteLine("span", 1, 2, 3, 4);
            Console.Error.WriteLine("error");
            // A fluent receiver is captured before its arguments. A static write
            // reads Out after its arguments have run.
            Console.Out.WriteLine(SwitchOut(Console.Error));
            Console.Write("captured");
            Console.WriteLine();
            Console.WriteLine(SwitchOut(current));
            output.WriteLine("STDOUT: saved=" + (Console.Out == current));
            Console.SetError(log);
            Console.Error.WriteLine("second");
            Console.SetOut(TextWriter.Null);
            Console.WriteLine("discard");
            output.WriteLine("STDOUT: null=" + (Console.Out == TextWriter.Null));
            using Stream rawOut = Console.OpenStandardOutput();
            using Stream rawError = Console.OpenStandardError();
            rawOut.Write("raw stdout\n"u8);
            rawError.Write("raw stderr\n"u8);
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
        Console.WriteLine("STDOUT: restored=" + (Console.Out == output && Console.Error == error));
        Console.WriteLine("STDOUT: log=" + log.Trace);
        Console.Error.WriteLine("E:capture=" + capture.ToString());
    }
}
