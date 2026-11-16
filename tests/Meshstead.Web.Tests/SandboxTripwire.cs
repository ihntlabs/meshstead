using System.Reflection;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>An <see cref="ISandboxClient"/> that counts every call made to it, and fails it.</summary>
public class SandboxTripwire : DispatchProxy
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Interlocked.Increment(ref _calls);
        throw new InvalidOperationException($"The sandbox was called ({targetMethod?.Name}).");
    }
}
