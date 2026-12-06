using System.Reflection;
using System.Runtime.CompilerServices;

namespace Fisher.Tests.Configuration;

/// <summary>
///     fisher#550: Fisher's net11.0 assemblies compile with runtime-async only when a build opts in with
///     <c>-p:FisherRuntimeAsync=true</c> (Directory.Build.props), which also defines <c>FISHER_RUNTIME_ASYNC</c>. It is
///     off by default for the .NET 11 release because crossgen2 (ReadyToRun) crashes on some runtime-async code
///     (dotnet/runtime#137734, jasperfx#1338); fisher#727 re-evaluates the default. The net10.0 assemblies never can,
///     because that runtime will not load runtime-async code. Modelled on Marten's <c>runtime_async_defaults_5886</c>
///     and Wolverine's <c>runtime_async_defaults_5150</c>.
/// </summary>
/// <remarks>
///     A property in Directory.Build.props that stops applying produces no build error and no failing behaviour test,
///     because async code works the same either way. It shows up only as allocations, so the assembly's own metadata
///     is what this checks. Fisher builds nothing at runtime through JasperFx's <c>GenerationRules</c>, so there is no
///     generated-code half to pin here.
/// </remarks>
public class runtime_async_defaults
{
    // MethodImplAttributes.Async, the flag the compiler sets on a runtime-async method.
    private const MethodImplAttributes AsyncFlag = (MethodImplAttributes)0x2000;

    [Fact]
    public void fisher_is_compiled_with_runtime_async_only_when_opted_in_on_net11()
    {
        var types = typeof(DocumentStore).Assembly.GetTypes();

        var runtimeAsyncMethods = types
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                          BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Count(m => (m.MethodImplementationFlags & AsyncFlag) != 0);

        var stateMachines = types
            .Where(t => typeof(IAsyncStateMachine).IsAssignableFrom(t) && t.IsDefined(typeof(CompilerGeneratedAttribute)))
            .ToArray();

#if NET11_0_OR_GREATER && FISHER_RUNTIME_ASYNC
        runtimeAsyncMethods.ShouldBeGreaterThan(0);

        // Async iterators are not converted by runtime-async, so only their state machines remain.
        stateMachines.Where(t => !IsAsyncIteratorStateMachine(t)).ShouldBeEmpty();
#else
        runtimeAsyncMethods.ShouldBe(0);
        stateMachines.ShouldNotBeEmpty();
#endif
    }

    // An async iterator's state machine also implements IAsyncEnumerator<T>.
    private static bool IsAsyncIteratorStateMachine(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType &&
                                      i.GetGenericTypeDefinition() == typeof(IAsyncEnumerator<>));
}
