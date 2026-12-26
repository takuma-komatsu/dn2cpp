using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace FilterSubset
{
    // Exception filters (`catch (E) when (cond)`). The compiler lowers each
    // filter into a separate IL region whose code ends in `endfilter`, yielding 1
    // (run this handler) or 0 (continue the search). Handlers on a try are tried
    // in order; a false filter falls through to the next clause, and if none match
    // the exception propagates to an outer handler.
    internal static class Program
    {
        // Three clauses on one try: filter, filter, typed catch-all. Exercises the
        // ordered dispatch chain (filter -> filter -> typed).
        private static string Pick(int n)
        {
            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException) when (n == 1)
            {
                return "one";
            }
            catch (InvalidOperationException) when (n == 2)
            {
                return "two";
            }
            catch (InvalidOperationException)
            {
                return "other";
            }
        }

        // A false filter on the inner try lets the exception bubble to the outer
        // catch (continue-search semantics: endfilter 0 re-raises).
        private static int Bubble(int n)
        {
            try
            {
                try
                {
                    throw new InvalidOperationException();
                }
                catch (InvalidOperationException) when (n > 100)
                {
                    return -1;
                }
            }
            catch (InvalidOperationException)
            {
                return 7;
            }

            return 0;
        }

        internal static void Run()
        {
            Console.WriteLine(Pick(1));   // one
            Console.WriteLine(Pick(2));   // two
            Console.WriteLine(Pick(3));   // other (both filters false)
            Console.WriteLine(Bubble(5)); // 7 (inner filter false -> outer catch)
        }

        // The throw frame must survive optimization so the trace can distinguish
        // the original throw from a new throw at the failed filter.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowForFilter(Exception first) => throw first;

        private static Exception NullMember(Exception first)
        {
            try { ThrowForFilter(first); }
            catch (InvalidOperationException e) when (e.InnerException.Message.Length > 0) { }
            catch (InvalidOperationException e) { return e; }
            return null;
        }

        private static Exception Divide(Exception first, int divisor)
        {
            try
            {
                try { ThrowForFilter(first); }
                catch (InvalidOperationException) when (1 / divisor > 0) { }
            }
            catch (Exception e) { return e; }
            return null;
        }

        private static bool ThrowInFilter()
        {
            Console.WriteLine("async filter entered");
            throw new FormatException("filter");
        }

        private static async Task<Exception> CallAfterYield(Exception first)
        {
            await Task.Yield();
            try { ThrowForFilter(first); }
            catch (InvalidOperationException) when (ThrowInFilter()) { }
            catch (InvalidOperationException e) { return e; }
            return null;
        }

        private static void Check(string label, Func<Exception, Exception> run)
        {
            var first = new InvalidOperationException("first");
            Exception caught;
            try { caught = run(first); }
            catch (Exception escaped)
            {
                Console.WriteLine(label + " escaped: " + escaped.GetType().Name);
                return;
            }
            if (caught is null)
                throw new Exception(label + " accepted a throwing filter");
            string trace = caught.StackTrace;
            Console.WriteLine(label + ": " + caught.GetType().Name + "/" + caught.Message
                + " same=" + ReferenceEquals(first, caught)
                + " origin=" + (trace is not null && trace.Contains(nameof(ThrowForFilter))));
        }

        internal static void RunThrowingFilters()
        {
            Check("filter null", NullMember);
            Check("filter divide", first => Divide(first, 0));
            Check("filter async", first => CallAfterYield(first).GetAwaiter().GetResult());
        }
    }
}
