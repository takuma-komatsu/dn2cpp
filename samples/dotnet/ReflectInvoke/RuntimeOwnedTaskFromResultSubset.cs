#nullable enable
using System;
using System.Threading.Tasks;

namespace ReflectInvoke;

internal static class RuntimeOwnedTaskFromResultSubset
{
    internal static void Run()
    {
        var definition = typeof(Task).GetMethod(nameof(Task.FromResult))!;
        var formal = definition.GetGenericArguments()[0];
        var closure = definition.MakeGenericMethod(typeof(int));
        var task = (Task<int>)closure.Invoke(null, new object[] { 73 })!;
        bool openSignature = definition.IsGenericMethodDefinition && formal.IsGenericParameter
            && definition.GetParameters()[0].ParameterType == formal
            && definition.ReturnType.GetGenericArguments()[0] == formal;
        bool closedSignature = !closure.IsGenericMethodDefinition && closure.GetGenericArguments()[0] == typeof(int)
            && closure.ReturnType == typeof(Task<int>);
        bool sameDefinition = definition.MetadataToken == closure.MetadataToken
            && ReferenceEquals(definition, closure.GetGenericMethodDefinition());
        Console.WriteLine($"runtime Task.FromResult<int>: {task.Result}/{openSignature}/{closedSignature}/{sameDefinition}");
    }
}
