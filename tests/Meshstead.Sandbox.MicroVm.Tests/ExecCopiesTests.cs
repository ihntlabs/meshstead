using System.Reflection;
using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The exec types exist twice until the host references the Abstractions project: public in <c>src/Meshstead.Sandbox.Abstractions/Exec.cs</c>,
/// and an internal copy in <c>src/Meshstead.Sandbox/Exec.cs</c> beside the rest of the seam the host compiles in. This project sees
/// both assemblies, so it holds the two to each other: the same types, of the same kinds, with the same members (names, member types,
/// signatures, enum values). It goes when the project split deletes the host's copy.
/// </summary>
public sealed class ExecCopiesTests
{
    private const string Namespace = "Meshstead.Sandbox.Abstractions";

    [Fact]
    public void the_hosts_copy_of_the_exec_types_is_the_seams()
    {
        var seam = typeof(IExecSession).Assembly;
        var host = typeof(SandboxHost).Assembly;
        var names = seam.GetTypes().Where(t => t.Namespace == Namespace && t.DeclaringType is null && !IsCompilerMade(t)).Select(t => t.Name)
            .Order(StringComparer.Ordinal).ToList();
        names.ShouldBe(["ExecRead", "ExecStream", "ExecUser", "IExecSession", "IPendingExec"], "control: the seam's exec types are not the ones this row knows");

        foreach (var name in names)
        {
            var theirs = seam.GetType($"{Namespace}.{name}", throwOnError: true)!;
            var ours = host.GetType($"{Namespace}.{name}");
            ours.ShouldNotBeNull($"the host has no copy of {name}");
            ours.IsPublic.ShouldBeFalse($"the host's copy of {name} is public: a project that sees both would find it twice");
            Shape(ours).ShouldBe(Shape(theirs), $"the host's copy of {name} differs from the seam's");
        }
    }

    /// <summary>A type's kind, base, interfaces, and every declared member as text, named by the types' names (the two assemblies differ).</summary>
    private static List<string> Shape(Type t)
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        List<string> shape =
        [
            $"kind {(t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : "class")}",
            $"base {Name(t.BaseType)}",
            .. t.GetInterfaces().Select(i => $"implements {Name(i)}").Order(StringComparer.Ordinal),
        ];
        if (t.IsEnum)
            shape.AddRange(Enum.GetNames(t).Select(n => $"value {n} = {Convert.ToInt64(Enum.Parse(t, n), System.Globalization.CultureInfo.InvariantCulture)}"));
        foreach (var member in t.GetMembers(Declared))
            shape.Add(member switch
            {
                MethodInfo m => $"method {Access(m)} {Name(m.ReturnType)} {m.Name}({Parameters(m)})",
                ConstructorInfo c => $"constructor {Access(c)} ({Parameters(c)})",
                PropertyInfo p => $"property {Name(p.PropertyType)} {p.Name} get={p.CanRead} set={p.CanWrite}",
                FieldInfo f => $"field {Name(f.FieldType)} {f.Name}{(f.IsStatic ? " static" : "")}",
                _ => $"{member.MemberType} {member.Name}",
            });
        return [.. shape.Order(StringComparer.Ordinal)];
    }

    private static string Access(MethodBase m) => m.IsPublic ? "public" : m.IsPrivate ? "private" : "other";

    private static string Parameters(MethodBase m) => string.Join(", ", m.GetParameters().Select(p => $"{Name(p.ParameterType)} {p.Name}"));

    /// <summary>A type's name with its generic arguments, without its assembly, so the same type of either copy reads the same.</summary>
    private static string Name(Type? t) => t is null ? "-"
        : t.IsGenericType ? $"{t.Namespace}.{t.Name}<{string.Join(",", t.GetGenericArguments().Select(Name))}>"
        : $"{t.Namespace}.{t.Name}";

    private static bool IsCompilerMade(Type t) => t.Name.StartsWith('<');
}
