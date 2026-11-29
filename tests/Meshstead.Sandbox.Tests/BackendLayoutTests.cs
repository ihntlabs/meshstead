using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// The sandbox's projects keep their backends apart (the microVM plan, §2), read from the project files themselves (every
/// ProjectReference followed, every PackageReference collected), so no build of a project outside this test's graph is needed:
/// <list type="bullet">
/// <item>Abstractions (the seam) references only the protocol project, and no container engine package;</item>
/// <item>the container backend reaches only Abstractions and the sandbox's protocol: not the microVM backend, not the host;</item>
/// <item>the microVM backend reaches only Abstractions and the protocol projects: no container engine package, not the host,
/// not the container backend;</item>
/// <item>no backend references the host, and no project but the container backend references the container engine's package;</item>
/// <item>the guest agent, which runs inside every microVM, references only the guest protocol, and the protocol nothing;</item>
/// <item>the sandbox's Dockerfile copies every project the sandbox references;</item>
/// <item>read from what NuGet restored, not only from the project files: the engine's packages are only in the container backend's
/// assets and the host's (<see cref="the_engine_is_restored_only_for_the_container_backend"/>; the microVM backend and the guest are
/// checked in Meshstead.Sandbox.MicroVm.Tests).</item>
/// </list>
/// And, read from the host's own compiled code: no type of the host uses the container engine's client
/// (<see cref="no_host_type_outside_the_container_backend_uses_the_engine"/>) or names a type of the container backend
/// (<see cref="no_neutral_host_type_names_the_container_backend"/>), but the two that register and start that backend
/// (<see cref="Registration"/>).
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
        packages.ShouldNotContain(p => p.StartsWith("Docker.DotNet", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void the_container_backend_reaches_only_the_seam_and_the_protocol()
    {
        var (projects, packages) = Closure(Containers);
        projects.ShouldBe([Abstractions, "Meshstead.SandboxProtocol"]);
        packages.ShouldContain("Docker.DotNet.Enhanced", "control: the container backend is the one that uses the engine");
    }

    /// <summary>
    /// The container engine's four settings are the container backend's (<c>ContainerSettings</c>, in its assembly), not the neutral
    /// settings', so the microVM backend depends on none of them and the container backend can be removed with them.
    /// </summary>
    [Fact]
    public void the_neutral_settings_name_no_container_engine_setting()
    {
        string[] engine = ["Endpoint", "SharedDirectory", "SharedDirectoryOnHost", "EgressDirectoryOnHost"];
        typeof(SandboxSettings).GetProperties().Select(p => p.Name).Intersect(engine).ShouldBeEmpty("a container engine setting is on the neutral settings");
        var container = typeof(PodmanBackend).Assembly.GetType("Meshstead.Sandbox.Containers.ContainerSettings");
        container.ShouldNotBeNull("ContainerSettings is not in the container backend's assembly");
        container.GetProperties().Select(p => p.Name).Order().ShouldBe(engine.Order());
    }

    /// <summary>The engine's client package is a direct reference of the container backend's project and of no other project under src.</summary>
    [Fact]
    public void only_the_container_backend_references_the_engine_package()
    {
        var src = Path.Combine(RepoRoot(), "src");
        Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .SelectMany(file => XDocument.Load(file).Descendants("PackageReference")
                .Select(e => (string?)e.Attribute("Include")).OfType<string>()
                .Where(p => p.StartsWith("Docker.DotNet", StringComparison.OrdinalIgnoreCase))
                .Select(p => $"{Path.GetFileNameWithoutExtension(file)}: {p}"))
            .Order(StringComparer.Ordinal).ShouldBe([$"{Containers}: Docker.DotNet.Enhanced"]);
    }

    /// <summary>
    /// What NuGet restored, not only what the project files name (a package that depends on the engine brings it in): of the projects
    /// this test project restores, the engine's packages are in the container backend's assets and the host's (through it), and in
    /// neither the seam's nor the protocol's. The microVM backend and the guest are checked in Meshstead.Sandbox.MicroVm.Tests, which
    /// restores them.
    /// </summary>
    [Fact]
    public void the_engine_is_restored_only_for_the_container_backend()
    {
        RestoredPackages.Engine(RestoredPackages.Of(Containers)).ShouldContain("Docker.DotNet.Enhanced", "control: the assets file is read");
        RestoredPackages.Engine(RestoredPackages.Of(Host)).ShouldContain("Docker.DotNet.Enhanced", "the host has it through the container backend");
        foreach (var project in new[] { Abstractions, "Meshstead.SandboxProtocol" })
            RestoredPackages.Engine(RestoredPackages.Of(project)).ShouldBeEmpty($"{project} restores the container engine");
    }

    [Fact]
    public void the_microvm_backend_reaches_no_container_engine_and_not_the_host()
    {
        var (projects, packages) = Closure(MicroVm);
        projects.ShouldContain(Abstractions);
        projects.ShouldAllBe(p => p == Abstractions || ProtocolProjects.Contains(p));
        projects.ShouldNotContain(Host);
        projects.ShouldNotContain(Containers);
        packages.ShouldNotContain(p => p.StartsWith("Docker.DotNet", StringComparison.OrdinalIgnoreCase), "the microVM backend must not use a container engine");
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
        foreach (var backend in new[] { Abstractions, Containers, MicroVm })
            Closure(backend).Projects.ShouldNotContain(Host, backend);
    }

    /// <summary>
    /// The host's types that may name the container backend and use the engine's client, by full name (not by namespace: the runner
    /// keeps the backend's namespace, and its log category with it, in the host's assembly). Each must still do both (an exception
    /// that outlived its reason is red too). The plan's T6 decides whether the runner becomes a backend factory in the backend's project.
    /// </summary>
    private static readonly Dictionary<string, string> Registration = new(StringComparer.Ordinal)
    {
        ["Meshstead.Sandbox.SandboxHost"] = "the registration: it makes the engine's client and the container placement (and becomes BackendRegistration)",
        ["Meshstead.Sandbox.Containers.ContainerSandboxRunner"] =
            "the container runner: a SandboxRunner that makes the seal, the container backend, the workspace machines and the checkpoints",
    };

    /// <summary>
    /// The container engine's client (Docker.DotNet) is used by no type of the host's assembly but <see cref="Registration"/>. Read from
    /// the compiled host: every type's base, interfaces, fields, properties, method signatures, generic constraints, custom attributes,
    /// locals, the types its <c>catch</c> clauses take (a plain typed catch is in the method's exception table, not its code) and every
    /// type, method and field its code refers to, with nested and compiler-made types (lambdas, async state machines) counted as the
    /// type that declares them. So an engine call reached through a variable, a field or another type's method shows, not only a
    /// <c>using</c>. Control: the same scan of the container backend's assembly sees its own use of the engine.
    /// </summary>
    [Fact]
    public void no_host_type_outside_the_container_backend_uses_the_engine()
    {
        Users(typeof(PodmanBackend).Assembly, IsEngine).Keys
            .ShouldContain(typeof(PodmanBackend).FullName!, "control: the scan does not see the container backend's engine calls");

        var uses = Users(typeof(SandboxHost).Assembly, IsEngine);
        uses.Keys.Where(t => !Registration.ContainsKey(t))
            .Select(t => $"{t}: {string.Join(", ", uses[t].Order(StringComparer.Ordinal).Take(3))}")
            .Order(StringComparer.Ordinal).ShouldBeEmpty("a host type outside the registration uses the container engine");
        Registration.Keys.Where(t => !uses.ContainsKey(t)).ShouldBeEmpty("an exception that no longer uses the engine: drop it from the list");
    }

    /// <summary>
    /// No type of the host's assembly but <see cref="Registration"/> names a type of the container backend: one of the container
    /// backend's assembly, or one of the host's own in that backend's namespace (the container runner, which lives in the host). The
    /// same scan as the engine's. The neutral host (the runner, the workspace machines, the checkpoints, the egress sockets, the API)
    /// reaches a backend only through the seam. Control: the registration does name it.
    /// </summary>
    [Fact]
    public void no_neutral_host_type_names_the_container_backend()
    {
        var backend = typeof(PodmanBackend).Assembly;
        var host = typeof(SandboxHost).Assembly;
        backend.GetName().Name.ShouldBe(Containers);
        typeof(ContainerSandboxRunner).Assembly.ShouldBe(host, "control: the container runner is the host's");
        var names = Users(host, t => t.Assembly == backend || (t.Assembly == host && t.Namespace == Containers));
        names.Keys.Where(t => !Registration.ContainsKey(t))
            .Select(t => $"{t}: {string.Join(", ", names[t].Order(StringComparer.Ordinal).Take(3))}")
            .Order(StringComparer.Ordinal).ShouldBeEmpty("a neutral host type names the container backend");
        Registration.Keys.Where(t => !names.ContainsKey(t)).ShouldBeEmpty("an exception that no longer names the backend: drop it from the list");
    }

    /// <summary>
    /// The host's types that may name the microVM backend, by full name: the registration, and the microVM runner, which keeps the
    /// backend's namespace (and its log category with it) in the host's assembly. Each must still name it.
    /// </summary>
    private static readonly Dictionary<string, string> VmRegistration = new(StringComparer.Ordinal)
    {
        ["Meshstead.Sandbox.SandboxHost"] = "the registration: it makes the microVM placement, the computer's checks and the microVM runner",
        ["Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner"] =
            "the microVM runner: a SandboxRunner that checks KVM and the bounds, and makes the microVM backend, the workspace machines and the checkpoints",
        ["Meshstead.Sandbox.MicroVm.BackupScheduler"] = "the nightly workspace backups: runs the microVM backend's WorkspaceBackups at its hour",
    };

    /// <summary>
    /// No type of the host's assembly but <see cref="VmRegistration"/> names a type of the microVM backend: one of its assembly, or one of
    /// the host's own in its namespace (the microVM runner). The same scan as the container backend's: the neutral host reaches a
    /// backend only through the seam, and the container runner never reaches the microVM one. Control: the registration does name it.
    /// </summary>
    [Fact]
    public void no_neutral_host_type_names_the_microvm_backend()
    {
        var backend = typeof(Meshstead.Sandbox.MicroVm.VmEgressPlacement).Assembly;
        var host = typeof(SandboxHost).Assembly;
        backend.GetName().Name.ShouldBe(MicroVm);
        typeof(Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner).Assembly.ShouldBe(host, "control: the microVM runner is the host's");
        var names = Users(host, t => t.Assembly == backend || (t.Assembly == host && t.Namespace == MicroVm));
        names.Keys.Where(t => !VmRegistration.ContainsKey(t))
            .Select(t => $"{t}: {string.Join(", ", names[t].Order(StringComparer.Ordinal).Take(3))}")
            .Order(StringComparer.Ordinal).ShouldBeEmpty("a neutral host type names the microVM backend");
        VmRegistration.Keys.Where(t => !names.ContainsKey(t)).ShouldBeEmpty("an exception that no longer names the backend: drop it from the list");
    }

    /// <summary>
    /// <c>deploy/sandbox.Dockerfile</c> copies each project the sandbox references (and the sandbox), no other: its project file before
    /// the restore, its sources between the restore and the publish. A reference added without its two lines fails the image's restore.
    /// </summary>
    [Fact]
    public void the_sandbox_dockerfile_copies_every_referenced_project()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "deploy", "sandbox.Dockerfile"));
        var restore = Array.FindIndex(lines, l => l == $"RUN dotnet restore src/{Host}/{Host}.csproj");
        var publish = Array.FindIndex(lines, l => l.StartsWith($"RUN dotnet publish src/{Host}/{Host}.csproj ", StringComparison.Ordinal));
        restore.ShouldBeGreaterThan(0, "the Dockerfile restores the sandbox project");
        publish.ShouldBeGreaterThan(restore, "the Dockerfile publishes the sandbox project after the restore");
        List<string> expected = [.. Closure(Host).Projects.Append(Host).Order(StringComparer.Ordinal)];
        expected.ShouldContain(Containers, "control: the sandbox references the container backend");

        static List<string> Copied(IEnumerable<string> lines, string pattern) =>
            [.. lines.Select(l => Regex.Match(l, pattern)).Where(m => m.Success).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal)];
        Copied(lines[..restore], @"^COPY src/([\w.]+)/\1\.csproj src/\1/$").ShouldBe(expected, "the project files copied before the restore");
        Copied(lines[(restore + 1)..publish], @"^COPY src/([\w.]+)/ src/\1/$").ShouldBe(expected, "the sources copied before the publish");
    }

    /// <summary>Each top-level type of <paramref name="assembly"/> that refers to a type <paramref name="target"/> picks, with the types it refers to.</summary>
    private static Dictionary<string, HashSet<string>> Users(Assembly assembly, Func<Type, bool> target)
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
            foreach (var engine in referenced.SelectMany(Expand).Where(target))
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
