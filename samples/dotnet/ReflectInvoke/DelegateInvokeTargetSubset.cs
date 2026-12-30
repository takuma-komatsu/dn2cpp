using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace DelegateInvokeTargetSubset;

// Converting a delegate to another delegate type, or binding a method group over its
// Invoke, compiles to `ldftn <source>::Invoke`: the new delegate's target is the source
// delegate, and invoking it runs the source's whole invocation list.
internal static class Program
{
    private struct Wide
    {
        public long A;
        public long B;
        public long C;
        public string Label;

        public Wide(long a, long b, long c, string label)
        {
            A = a;
            B = b;
            C = c;
            Label = label;
        }

        public override string ToString() => Label + ":" + (A + B + C);
    }

    private delegate void Exchange(ref int value, out string text);
    private delegate void ExchangeView(ref int value, out string text);
    private delegate T Echo<T>(T value);

    private static string log = "";

    private static void First() => log += "1";

    private static void Second() => log += "2";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Func<int, string> Missing() => null;

    private static Func<T, T> Rewrap<T>(Func<T, T> source) => new Func<T, T>(source.Invoke);

    private static Converter<T, string> AsConverter<T>(Func<T, string> source) => new Converter<T, string>(source);

    internal static void Run()
    {
        Console.WriteLine("== delegate invoke targets ==");
        Func<int, string> name = i => "n" + i;
        var converter = new Converter<int, string>(name);
        Console.WriteLine("converter=" + string.Join(",", new List<int> { 3, 1, 2 }.ConvertAll(converter))
            + " target=" + ReferenceEquals(converter.Target, name) + " method=" + converter.Method.Name
            + "/" + converter.Method.DeclaringType.Name + " entries=" + converter.GetInvocationList().Length
            + " dynamic=" + converter.DynamicInvoke(9));
        Action first = First;
        Action again = new Action(first.Invoke);
        Action group = first.Invoke;
        log = "";
        again();
        group();
        Console.WriteLine("same type=" + log + " equal=" + again.Equals(group)
            + " target=" + ReferenceEquals(again.Target, first) + " self=" + again.Equals(first));
        Echo<string> shout = s => s + "!";
        Echo<string> echoAgain = new Echo<string>(shout.Invoke);
        Func<string, string> echoFunc = shout.Invoke;
        Echo<int> twice = x => x * 2;
        Func<int, int> twiceFunc = twice.Invoke;
        Console.WriteLine("generic=" + echoAgain("a") + "/" + echoFunc("b") + "/" + twiceFunc(21)
            + "/" + Rewrap<string>(s => s + "?")("c") + "/" + Rewrap<int>(x => x + 1)(41)
            + "/" + AsConverter<long>(v => "L" + v)(7));
        Action both = First;
        both += Second;
        Action wrapped = new Action(both.Invoke);
        log = "";
        wrapped();
        (wrapped + first)();
        Func<int> counts = () => 1;
        counts += () => 2;
        Func<int> lastCount = counts.Invoke;
        Console.WriteLine("multicast=" + log + " entries=" + wrapped.GetInvocationList().Length + "/"
            + both.GetInvocationList().Length + " last=" + lastCount());
        Exchange exchange = (ref int value, out string text) => { value += 10; text = "t" + value; };
        exchange += (ref int value, out string text) => { value *= 2; text = "u" + value; };
        var view = new ExchangeView(exchange.Invoke);
        int number = 1;
        view(ref number, out string written);
        Console.WriteLine("by-ref=" + number + "/" + written);
        Func<int, Wide> make = n => new Wide(n, n * 2, n * 3, "w");
        Func<int, Wide> makeAgain = make.Invoke;
        Func<(int, string)> pair = () => (5, "p");
        Func<(int, string)> pairAgain = new Func<(int, string)>(pair.Invoke);
        Console.WriteLine("struct=" + makeAgain(2) + "/" + pairAgain());
        Func<string> text = () => "covariant";
        Func<object> boxed = new Func<object>(text.Invoke);
        Action<object> sink = o => log = "sink:" + o;
        Action<string> narrowed = new Action<string>(sink.Invoke);
        narrowed("x");
        Console.WriteLine("variance=" + boxed() + "/" + log);
        Func<NumberFormatInfo, string> separator = f => f.NumberDecimalSeparator;
        var separatorConverter = new Converter<NumberFormatInfo, string>(separator);
        Func<CultureInfo, NumberFormatInfo> format = c => c.NumberFormat;
        Func<CultureInfo, NumberFormatInfo> formatAgain = format.Invoke;
        Console.WriteLine("headerless=" + separatorConverter(NumberFormatInfo.InvariantInfo) + "/"
            + formatAgain(CultureInfo.InvariantCulture).NumberGroupSeparator);
        try
        {
            var none = new Converter<int, string>(Missing());
            Console.WriteLine("null source=" + (none is null));
        }
        catch (Exception ex)
        {
            Console.WriteLine("null source=" + ex.GetType().Name);
        }
        Func<int, int> offsets = x => x + 100;
        offsets += x => x + 200;
        Func<int, int> loaded = LdftnLocalSubset.Program.InvokeVirtualLoad(offsets);
        Console.WriteLine("virtual load=" + loaded(1) + " target=" + ReferenceEquals(loaded.Target, offsets)
            + " method=" + loaded.Method.Name + " entries=" + loaded.GetInvocationList().Length);
        try
        {
            Console.WriteLine("virtual load null=" + (LdftnLocalSubset.Program.InvokeVirtualLoad(null) is null));
        }
        catch (Exception ex)
        {
            Console.WriteLine("virtual load null=" + ex.GetType().Name);
        }
        Console.WriteLine("delegate invoke targets end");
    }

    private interface IStamp<T>
    {
        string Stamp(CultureInfo culture);
        string Pair(T value, NumberFormatInfo format);
    }

    private class Stamper<T> : IStamp<T>
    {
        public virtual string Stamp(CultureInfo culture) => "stamp " + culture.Name;
        public virtual string Pair(T value, NumberFormatInfo format) => value + format.NegativeSign;
        public virtual CultureInfo Make(string name) => new CultureInfo(name);
    }

    private abstract class Seal<T>
    {
        public abstract string Press(T value);
    }

    private sealed class WaxSeal<T> : Seal<T>
    {
        public override string Press(T value) => "seal " + value;
    }

    private sealed class LoudStamper : Stamper<CultureInfo>
    {
        public override string Stamp(CultureInfo culture) => "STAMP " + culture.Name;
        public override CultureInfo Make(string name) => new CultureInfo(name + "-CA");
    }

    // A class or interface slot passes a literal culture type raw and a type parameter's
    // boxed, while a delegate boxes both. The binding keeps the slot's method.
    internal static void RunCultureSlots()
    {
        Console.WriteLine("== delegates over culture slots ==");
        var french = new CultureInfo("fr-FR");
        foreach (Stamper<CultureInfo> stamper in new[] { new Stamper<CultureInfo>(), new LoudStamper() })
        {
            IStamp<CultureInfo> contract = stamper;
            Func<CultureInfo, string> stamp = stamper.Stamp;
            Func<CultureInfo, string> contractStamp = contract.Stamp;
            Console.WriteLine("parameter=" + stamp(french) + "/" + contractStamp(french)
                + " method=" + stamp.Method.DeclaringType.Name + "/" + contractStamp.Method.DeclaringType.Name
                + " same=" + stamp.Equals(contractStamp) + "/" + (stamp.GetHashCode() == contractStamp.GetHashCode())
                + "/" + (Delegate.Remove(stamp, contractStamp) is null));
            Func<CultureInfo, NumberFormatInfo, string> pair = stamper.Pair;
            Func<CultureInfo, NumberFormatInfo, string> contractPair = contract.Pair;
            Console.WriteLine("type parameter=" + pair(french, french.NumberFormat)
                + "/" + contractPair(french, french.NumberFormat));
            Func<string, CultureInfo> make = stamper.Make;
            Func<string, object> makeObject = make;
            Console.WriteLine("return=" + make("fr").Name + "/" + makeObject("fr"));
        }
        Seal<CultureInfo> seal = new WaxSeal<CultureInfo>();
        Func<CultureInfo, string> press = seal.Press;
        Console.WriteLine("abstract slot=" + press(french) + "/" + seal.Press(french));
        Console.WriteLine("delegates over culture slots end");
    }

    private interface ICheck
    {
        bool Same(CultureInfo first, object second);
    }

    private interface ISource<out T>
    {
        T Take();
        T TakeFor<TKey>();
    }

    private class Cell<T>
    {
        public virtual string Name(T value) => "cell";
        public virtual bool Same(T first, object second) => ReferenceEquals(first, second);
        public bool Holds(T first, object second) => ReferenceEquals(first, second);
    }

    private sealed class CheckedCell : Cell<CultureInfo>, ICheck
    {
    }

    private sealed class NamedCell : Cell<CultureInfo>
    {
        public override string Name(CultureInfo value) => value.Name;
    }

    private class Giver
    {
        public virtual object Give() => null;
    }

    private sealed class CultureGiver : Giver, ISource<CultureInfo>
    {
        public override CultureInfo Give() => new CultureInfo("de-DE");
        public CultureInfo Take() => new CultureInfo("it-IT");
        public CultureInfo TakeFor<TKey>() => new CultureInfo("es-ES");
    }

    private struct CultureCoin : ISource<CultureInfo>
    {
        public CultureInfo Take() => new CultureInfo("nl-NL");
        public CultureInfo TakeFor<TKey>() => Take();
    }

    private sealed class NameOrder : IComparer<object>
    {
        public int Compare(object first, object second) =>
            string.CompareOrdinal(((CultureInfo)first).Name, ((CultureInfo)second).Name);
    }

    private sealed class Ready<T>(T result) : IValueTaskSource<T>
    {
        public T GetResult(short token) => result;
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;
        public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            continuation(state);
    }

    private static IEnumerable<CultureInfo> Cultures()
    {
        yield return new CultureInfo("fr-FR");
        yield return new CultureInfo("de-DE");
    }

    private static async Task<string> Read<T>(Task<T> task) => (await task).ToString();

    // The declaration that opened a slot may spell CultureInfo where the body reads a type
    // parameter, or a type parameter or object where the body spells CultureInfo.
    internal static void RunErasedCultureSlots()
    {
        Console.WriteLine("== culture slots read as objects ==");
        var french = new CultureInfo("fr-FR");
        ICheck check = new CheckedCell();
        Func<CultureInfo, object, bool> same = check.Same;
        Console.WriteLine("shared body under a culture slot=" + check.Same(french, french) + "/" + same(french, french));
        Cell<CultureInfo> cell = new NamedCell();
        Func<CultureInfo, string> name = cell.Name;
        Console.WriteLine("culture body under a shared slot=" + name(french) + " invoked shared body="
            + typeof(Cell<CultureInfo>).GetMethod("Holds").Invoke(cell, new object[] { french, french }));
        Giver giver = new CultureGiver();
        Func<object> give = giver.Give;
        Console.WriteLine("covariant=" + giver.Give() + "/" + give());
        foreach (ISource<object> source in new ISource<object>[] { new CultureGiver(), new CultureCoin() })
        {
            Func<object> take = source.Take;
            Console.WriteLine("variant=" + source.Take() + "/" + take() + "/" + source.TakeFor<int>());
        }
        foreach (object culture in (IEnumerable<object>)Cultures())
            Console.WriteLine("iterator=" + culture);
        var ordered = new List<CultureInfo> { new CultureInfo("de-DE"), french };
        Console.WriteLine("joined=" + string.Join(",", Cultures())
            + " found=" + ordered.BinarySearch(french, new NameOrder()));
        Console.WriteLine("value task=" + new ValueTask<CultureInfo>(new Ready<CultureInfo>(french), 0).GetAwaiter().GetResult().Name);
        ISource<CultureInfo> giving = new CultureGiver();
        object[] results = Task.WhenAll(new ValueTask<CultureInfo>(new Ready<CultureInfo>(french), 0).AsTask(),
            Task.Run<CultureInfo>(giving.Take)).Result;
        Console.WriteLine("tasks=" + ReferenceEquals(results[0], french) + "/" + results[1] + "/" + Read(Task.FromResult(french)).Result
            + "/" + Task.Run<CultureInfo>(giving.Take).Result.Name);
        CultureInfo[] sorted = { french, new CultureInfo("de-DE") };
        sorted.AsSpan().Sort(new NameOrder());
        Console.WriteLine("sorted=" + sorted[0]);
        Console.WriteLine("culture slots read as objects end");
    }
}
