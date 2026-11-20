using System.Reflection;
using System.Reflection.Emit;
using System.Xml.Linq;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// The sandbox's projects keep their backends apart (the microVM plan, §2), read from the project files themselves (every
/// ProjectReference followed, every PackageReference collected), so no build of a project outside this test's graph is needed:
/// <list type="bullet">
/// <item>Abstractions (the seam) references only the protocol project, and no container engine package;</item>
/// <item>the microVM backend reaches only Abstractions and the protocol projects: no container engine package, not the host,
/// not the container backend;</item>
/// <item>no backend references the host;</item>
/// <item>the guest agent, which runs inside every microVM, references only the guest protocol, and the protocol nothing.</item>
/// </list>
/// And, read from the host's own compiled code (<see cref="no_host_type_outside_the_container_backend_uses_the_engine"/>): no type of the
/// host outside the container backend's namespace uses the container engine's client, but the registration and the temporary
/// exceptions it names.
/// </summary>
public sealed class BackendLayoutTests
{
    private const string Abstractions = "Meshstead.Sandbox.Abstractions";
    private const string MicroVm = "Meshstead.Sandbox.MicroVm";
    private const string Host = "Meshstead.Sandbox";
    private const string Containers = "Meshstead.Sandbox.Containers";
    private static readonly string[] ProtocolProjects = ["Meshstead.SandboxProtocol", "Meshstead.GuestProtocol"];

    [Fact]
    public void the_seam_references_only_the_protocol()
    {
        var (projects, packages) = Closure(Abstractions);
        projects.ShouldBe(["Meshstead.SandboxProtocol"]);
        packages.ShouldNotContain(p => p.StartsWith("Docker.DotNet", StringComparison.Ordinal));
    }

    [Fact]
    public void the_microvm_backend_reaches_no_container_engine_and_not_the_host()
    {
        var (projects, packages) = Closure(MicroVm);
        projects.ShouldContain(Abstractions);
        projects.ShouldAllBe(p => p == Abstractions || ProtocolProjects.Contains(p));
        projects.ShouldNotContain(Host);
        projects.ShouldNotContain(Containers);
        packages.ShouldNotContain(p => p.StartsWith("Docker.DotNet", StringComparison.Ordinal), "the microVM backend must not use a container engine");
    }

    [Fact]
    public void the_guest_agent_references_only_the_guest_protocol()
    {
        var (projects, packages) = Closure("Meshstead.GuestAgent");
        projects.ShouldBe(["Meshstead.GuestProtocol"]);
        packages.ShouldBeEmpty();
        Closure("Meshstead.GuestProtocol").Projects.ShouldBeEmpty();
        Closure("Meshstead.GuestProtocol").Packages.ShouldBeEmpty();
    }

    [Fact]
    public void no_backend_references_the_host()
    {
        foreach (var backend in new[] { Abstractions, MicroVm })
            Closure(backend).Projects.ShouldNotContain(Host, backend);
    }

    /// <summary>
    /// The registration, which makes the engine's client, and the types that still use it from the host's own namespace, each for a
    /// reason that a later task of the plan removes. Each must still use the engine (an exception that outlived its reason is red too).
    /// </summary>
    private static readonly Dictionary<string, string> MayUseTheEngine = new(StringComparer.Ordinal)
    {
        ["Meshstead.Sandbox.SandboxHost"] = "the registration: it makes the engine's client (and becomes BackendRegistration)",
        ["Meshstead.Sandbox.WorkspaceContainers"] = "temporary: the shim the renames (T4c) delete; it keeps the seal's one container create, pinned by file",
        ["Meshstead.Sandbox.PodmanSandboxRunner"] = "temporary: the shim the renames (T4c) delete",
        ["Meshstead.Sandbox.SealFlags"] = "temporary: the container seal, named by the tests in the host's namespace until it moves with Containers/ (T5)",
        ["Meshstead.Sandbox.HelperFlags"] = "temporary: the checkpoint helper's flags, named by the tests in the host's namespace until they move (T5)",
        ["Meshstead.Sandbox.ProfileFile"] = "temporary: the seccomp profile file, named by the tests in the host's namespace until it moves (T5)",
    };

    /// <summary>
    /// The container engine's client (Docker.DotNet) is used only by the container backend (<see cref="Containers"/>'s namespace) and by
    /// <see cref="MayUseTheEngine"/>. Read from the compiled host: every type's base, interfaces, fields, properties, method signatures,
    /// generic constraints, custom attributes, locals, the types its <c>catch</c> clauses take (a plain typed catch is in the method's
    /// exception table, not its code) and every type, method and field its code refers to, with nested and compiler-made types (lambdas,
    /// async state machines) counted as the type that declares them. So an engine call reached through a variable, a field or another type's method shows,
    /// not only a <c>using</c>. Controls: the scan sees the container backend's own use of the engine.
    /// </summary>
    [Fact]
    public void no_host_type_outside_the_container_backend_uses_the_engine()
    {
        var uses = EngineUsers(typeof(SandboxHost).Assembly);

        uses.Keys.ShouldContain("Meshstead.Sandbox.Containers.PodmanBackend", "control: the scan does not see the container backend's engine calls");
        uses.Keys.Where(t => !t.StartsWith(Containers + ".", StringComparison.Ordinal) && !MayUseTheEngine.ContainsKey(t))
            .Select(t => $"{t}: {string.Join(", ", uses[t].Order(StringComparer.Ordinal).Take(3))}")
            .Order(StringComparer.Ordinal).ShouldBeEmpty("a host type outside the container backend uses the container engine");
        MayUseTheEngine.Keys.Where(t => !uses.ContainsKey(t)).ShouldBeEmpty("an exception that no longer uses the engine: drop it from the list");
    }

    /// <summary>Each top-level type of <paramref name="assembly"/> that refers to an engine type, with the engine types it refers to.</summary>
    private static Dictionary<string, HashSet<string>> EngineUsers(Assembly assembly)
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var users = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            var owner = type;
            while (owner.DeclaringType is not null) owner = owner.DeclaringType;
            var referenced = new List<Type>();
            if (type.BaseType is { } baseType) referenced.Add(baseType);
            referenced.AddRange(type.GetInterfaces());
            referenced.AddRange(type.GetFields(Declared).Select(f => f.FieldType));
            referenced.AddRange(type.GetProperties(Declared).Select(p => p.PropertyType));
            referenced.AddRange(Attributes(type));
            referenced.AddRange(type.GetFields(Declared).SelectMany(Attributes));
            referenced.AddRange(type.GetProperties(Declared).SelectMany(Attributes));
            if (type.IsGenericTypeDefinition) referenced.AddRange(type.GetGenericArguments().SelectMany(a => a.GetGenericParameterConstraints()));
            foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            {
                referenced.AddRange(Signature(method));
                referenced.AddRange(Attributes(method));
                referenced.AddRange(method.GetParameters().SelectMany(p => p.GetCustomAttributesData().Select(a => a.AttributeType)));
                if (method.IsGenericMethodDefinition) referenced.AddRange(method.GetGenericArguments().SelectMany(a => a.GetGenericParameterConstraints()));
                if (method.GetMethodBody() is not { } body) continue;
                referenced.AddRange(body.LocalVariables.Select(l => l.LocalType));
                referenced.AddRange(body.ExceptionHandlingClauses.Where(c => c.Flags == ExceptionHandlingClauseOptions.Clause).Select(c => c.CatchType!));
                referenced.AddRange(CodeReferences(method, body.GetILAsByteArray() ?? []));
            }
            foreach (var engine in referenced.SelectMany(Expand).Where(IsEngine))
            {
                if (!users.TryGetValue(owner.FullName!, out var set)) users[owner.FullName!] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(engine.FullName ?? engine.Name);
            }
        }
        return users;
    }

    /// <summary>The types of a member's custom attributes and of their arguments (a <c>typeof</c> in an attribute names a type too).</summary>
    private static IEnumerable<Type> Attributes(MemberInfo member) =>
        member.GetCustomAttributesData().SelectMany(a => new[] { a.AttributeType }
            .Concat(a.ConstructorArguments.Concat(a.NamedArguments.Select(n => n.TypedValue)).Select(v => v.Value).OfType<Type>()));

    private static bool IsEngine(Type t) =>
        (t.Namespace ?? "").StartsWith("Docker.DotNet", StringComparison.Ordinal) || (t.Assembly.GetName().Name ?? "").StartsWith("Docker.DotNet", StringComparison.Ordinal);

    /// <summary>A type with its generic arguments and element types, all the way down.</summary>
    private static IEnumerable<Type> Expand(Type t)
    {
        yield return t;
        if (t.HasElementType && t.GetElementType() is { } element)
            foreach (var e in Expand(element)) yield return e;
        if (t.IsGenericType && !t.IsGenericTypeDefinition)
            foreach (var a in t.GetGenericArguments().SelectMany(Expand)) yield return a;
    }

    private static IEnumerable<Type> Signature(MethodBase method)
    {
        if (method is MethodInfo info) yield return info.ReturnType;
        foreach (var p in method.GetParameters()) yield return p.ParameterType;
        if (method.DeclaringType is { } declaring) yield return declaring;
    }

    /// <summary>Every operand of <paramref name="il"/> that names a type, a field or a method, resolved in the method's own generic context.</summary>
    private static IEnumerable<Type> CodeReferences(MethodBase method, byte[] il)
    {
        var typeArgs = method.DeclaringType is { IsGenericType: true } d ? d.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var found = new List<Type>();
        for (var i = 0; i < il.Length;)
        {
            var code = il[i] == 0xFE ? TwoByte[il[i + 1]] : OneByte[il[i]];
            i += il[i] == 0xFE ? 2 : 1;
            switch (code.OperandType)
            {
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                    var token = BitConverter.ToInt32(il, i);
                    switch (method.Module.ResolveMember(token, typeArgs, methodArgs))
                    {
                        case Type t: found.Add(t); break;
                        case FieldInfo f: found.Add(f.FieldType); if (f.DeclaringType is { } fd) found.Add(fd); break;
                        case MethodBase m: found.AddRange(Signature(m)); if (m.IsGenericMethod) found.AddRange(m.GetGenericArguments()); break;
                    }
                    i += 4;
                    break;
                case OperandType.InlineSwitch:
                    i += 4 + 4 * BitConverter.ToInt32(il, i);
                    break;
                default:
                    i += OperandSize(code.OperandType);
                    break;
            }
        }
        return found;
    }

    private static int OperandSize(OperandType operand) => operand switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        _ => 4,
    };

    private static readonly OpCode[] OneByte = new OpCode[256];
    private static readonly OpCode[] TwoByte = new OpCode[256];

    static BackendLayoutTests()
    {
        foreach (var code in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!))
        {
            var value = (ushort)code.Value;
            if (code.Size == 1) OneByte[value] = code;
            else TwoByte[value & 0xFF] = code;
        }
    }

    /// <summary>Every project <paramref name="project"/> reaches by ProjectReference, and every package any of them references directly.</summary>
    private static (List<string> Projects, List<string> Packages) Closure(string project)
    {
        var src = Path.Combine(RepoRoot(), "src");
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var packages = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([Path.Combine(src, project, project + ".csproj")]);
        while (queue.Count > 0)
        {
            var file = queue.Dequeue();
            File.Exists(file).ShouldBeTrue($"{file} is referenced but missing");
            var doc = XDocument.Load(file);
            foreach (var package in doc.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include")).OfType<string>())
                packages.Add(package);
            foreach (var reference in doc.Descendants("ProjectReference").Select(e => (string?)e.Attribute("Include")).OfType<string>())
            {
                var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, reference.Replace('\\', '/')));
                if (seen.Add(Path.GetFileNameWithoutExtension(path))) queue.Enqueue(path);
            }
        }
        return ([.. seen], [.. packages]);
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Meshstead.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
