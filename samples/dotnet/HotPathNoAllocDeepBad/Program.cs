using System;
using System.Threading.Tasks;

namespace Dn2Cpp.Runtime
{
    // Internal copy of Dn2Cpp.Runtime.HotPathAttribute (matched by full name only).
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    internal sealed class HotPathAttribute : Attribute
    {
        public bool SkipBoundsChecks { get; set; }
        public bool NoAlloc { get; set; }
    }
}

namespace HotPathNoAllocDeepBad
{
    using Dn2Cpp.Runtime;

    internal sealed class Node
    {
        public int V;
    }

    /// <summary>A [HotPath(NoAlloc = true)] method that allocates two calls deep —
    /// the marked <c>Compute</c> is itself clean, but the plain static helper it
    /// calls (<c>Build</c>) allocates a reference type (<c>new Node()</c>).
    /// Transpiling this must FAIL (error: / exit 2), and the reported call chain
    /// must name the intermediate helper <c>Build</c>. A second call chain reaches
    /// an opaque C++ body whose preamble allocates. A generic Unwrap forwarder
    /// reaches the shared body that can allocate a promise.</summary>
    internal static class Program
    {
        [HotPath(NoAlloc = true)]
        private static int Compute(int n)
        {
            return Build(n).V;
        }

        private static Node Build(int n)
        {
            return new Node { V = n * 3 };
        }

        [HotPath(NoAlloc = true)]
        private static int ComputeNative() => CallNative();

        private static int CallNative() => NativeLeaf();

        [InlineCppPreamble("static int32_t allocate_for_probe() { return dn2cpp_alloc(sizeof(int32_t)) ? 42 : 0; }")]
        [InlineCpp("return allocate_for_probe();")]
        private static int NativeLeaf() => 42;

        [HotPath(NoAlloc = true)]
        private static Task<int> Flatten(Task<Task<int>> outer) => outer.Unwrap();

        private static void Main()
        {
            Console.WriteLine(Compute(7));
            Console.WriteLine(ComputeNative());
            var outer = new TaskCompletionSource<Task<int>>();
            Task<int> result = Flatten(outer.Task);
            outer.SetResult(Task.FromResult(7));
            Console.WriteLine(result.Result);
        }
    }
}
