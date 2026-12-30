using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;

namespace MemberHandleSubset
{
    internal sealed class Named
    {
        public string Tag = "tag";

        public Named(string name) { Name = name; }

        public string Name { get; }
    }

    internal sealed class Box<T>
    {
        public string Describe<U>(T value, U other) => typeof(T).Name + " " + value + ", " + typeof(U).Name + " " + other;

        // One body serves several instantiations, and its token names a member of each.
        internal MethodInfo Token<U>()
        {
            Expression<Func<Box<T>, T, U, string>> value = (box, item, other) => box.Describe<U>(item, other);
            return ((MethodCallExpression)value.Body).Method;
        }
    }

    internal static class Program
    {
        private static readonly int LocalField = 42;

        internal static void Run()
        {
            Console.WriteLine("== ldtoken member handles ==");
            Probe("memberref-method", () =>
            {
                Expression<Func<string>> value = () => string.Concat("a", "b");
                Console.WriteLine(value.Body.NodeType);
            });
            Probe("methoddef", () =>
            {
                Expression<Func<int>> value = () => LocalMethod();
                Console.WriteLine(value.Body.NodeType);
            });
            Probe("methodspec", () =>
            {
                Expression<Func<int>> value = () => Identity<int>(1);
                Console.WriteLine(value.Body.NodeType);
            });
            Probe("fielddef", () =>
            {
                Expression<Func<int>> value = () => LocalField;
                Console.WriteLine(value.Body.NodeType);
            });
            Probe("memberref-field", () =>
            {
                Expression<Func<string>> value = () => string.Empty;
                Console.WriteLine(value.Body.NodeType);
            });
            // Only these tokens name the members below, so each one has to keep its member callable.
            Probe("callable-method", () =>
            {
                Expression<Func<string, string>> value = x => x.TrimEnd();
                Console.WriteLine("[" + ((MethodCallExpression)value.Body).Method.Invoke(" padded ", null) + "]");
            });
            Probe("callable-constructor", () =>
            {
                Expression<Func<Named>> value = () => new Named("unused");
                var made = (Named)((NewExpression)value.Body).Constructor.Invoke(new object[] { "made" });
                Console.WriteLine(made.Name);
            });
            Probe("runtime-constructor", () =>
            {
                Expression<Func<TaskCompletionSource<char>>> value = () => new TaskCompletionSource<char>("unused");
                var made = (TaskCompletionSource<char>)((NewExpression)value.Body).Constructor.Invoke(new object[] { "state" });
                Console.WriteLine(made.Task.AsyncState);
            });
            Probe("accessor-property", () =>
            {
                Expression<Func<Named, string>> value = x => x.Name;
                Console.WriteLine(((PropertyInfo)((MemberExpression)value.Body).Member).GetValue(new Named("read")));
            });
            Probe("readable-field", () =>
            {
                Expression<Func<Named, string>> value = x => x.Tag;
                Console.WriteLine(((FieldInfo)((MemberExpression)value.Body).Member).GetValue(new Named("unused")));
            });
            Probe("generic-context", () =>
            {
                Console.WriteLine(new Box<string>().Token<object>().Invoke(new Box<string>(), new object[] { "a", "b" }));
                Console.WriteLine(new Box<object>().Token<string>().Invoke(new Box<object>(), new object[] { "c", "d" }));
                Console.WriteLine(new Box<int>().Token<string>().Invoke(new Box<int>(), new object[] { 1, "e" }));
            });
            Probe("task-factory", () =>
            {
                Expression<Func<Task<char>>> value = () => Task.FromResult('x');
                Console.WriteLine(((Task<char>)((MethodCallExpression)value.Body).Method.Invoke(null, new object[] { 'y' })).Result);
            });
            Probe("same-as-by-name", () =>
            {
                Expression<Func<string, string>> call = x => x.TrimStart();
                Expression<Func<Named, string>> read = x => x.Tag;
                MemberInfo method = ((MethodCallExpression)call.Body).Method, field = ((MemberExpression)read.Body).Member;
                MemberInfo namedMethod = typeof(string).GetMethod("TrimStart", Type.EmptyTypes), namedField = typeof(Named).GetField("Tag");
                Console.WriteLine(method == namedMethod && method.GetHashCode() == namedMethod.GetHashCode());
                Console.WriteLine(field == namedField && field.GetHashCode() == namedField.GetHashCode());
            });
        }

        // The runtime's type-info of System.Type lists no field.
        internal static void RunRuntimeField()
        {
            Expression<Func<object>> value = () => Type.Missing;
            var field = (FieldInfo)((MemberExpression)value.Body).Member;
            Console.WriteLine("runtime field handle=" + ReferenceEquals(field.GetValue(null), Type.Missing) + "/" + (field == typeof(Type).GetField("Missing")));
        }

        private static void Probe(string label, Action build)
        {
            try
            {
                build();
                Console.WriteLine(label + "=built");
            }
            catch (PlatformNotSupportedException e)
            {
                Console.WriteLine(label + "=" + e.GetType().Name);
            }
        }

        private static int LocalMethod() => 1;

        private static T Identity<T>(T value) => value;
    }
}
