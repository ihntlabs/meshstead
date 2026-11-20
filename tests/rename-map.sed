# The renames of microVM plan T4c, applied to the tests only: `sed -f tests/rename-map.sed` over origin/dev's tests (the tests as
# they were before the renames) gives this commit's tests byte for byte, except the fixture files tests/check-rename-map.sh names.
# The shims PodmanSandboxRunner and WorkspaceContainers are gone; the container runner is Containers.ContainerSandboxRunner, its
# workspace machines are SandboxRunner.Machines (WorkspaceMachines), and what only containers have is named on the container types.
# Specific rules come first: the general renames at the end would otherwise turn these into names that do not exist.

# SealLayoutTests pins every container create by file name, sorted. The workspace container's create is in PodmanBackend.cs now
# (it sorts before ProfileFile.cs), and the helper's in HelperContainers.cs (still first).
/^ *"WorkspaceContainers\.cs: seal\.Profile\.CreateContainerAsync(",$/d
s/^\( *\)"ProfileFile\.cs: CreateContainerAsync(",$/\1"PodmanBackend.cs: seal.Profile.CreateContainerAsync(",\n\1"ProfileFile.cs: CreateContainerAsync(",/
s/"Checkpoints\.cs: helper\.Profile\.CreateContainerAsync("/"HelperContainers.cs: helper.Profile.CreateContainerAsync("/

# BackendLayoutTests: the two shims' temporary exceptions go with the shims.
/^ *\["Meshstead\.Sandbox\.WorkspaceContainers"\] = /d
/^ *\["Meshstead\.Sandbox\.PodmanSandboxRunner"\] = /d

# Container constants and timings, by the type that owns them. Two different 10 s bounds were both named
# WorkspaceContainers.RemoveTimeout (the inherited WorkspaceMachines one). WorkspaceLifecycleTests' two lines time a delete, which
# waits WorkspaceMachines.RemoveTimeout for the commands in flight (SandboxRunner.DeleteWorkspaceAsync's preempt), so they keep
# that one; this rule is keyed on those two lines only. StalledEngineTests' four time the engine's remove and grant, which is
# PodmanBackend's own bound, so the rule after it names that.
/ShouldBeGreaterThan(WorkspaceContainers\.RemoveTimeout - \|RemoveTimeout + TimeSpan\.FromSeconds(20)/s/\bWorkspaceContainers\.RemoveTimeout\b/WorkspaceMachines.RemoveTimeout/g
s/\bWorkspaceContainers\.ImageChanged\b/PodmanBackend.ImageChanged/g
s/\bWorkspaceContainers\.RemoveTimeout\b/PodmanBackend.RemoveTimeout/g
s/\bPodmanSandboxRunner\.MemoryEvents\b/PodmanBackend.MemoryEvents/g
s/\bCheckpoints\.PresenceOf\b/ContainerWorkspaceStore.PresenceOf/g

# The runner's neutral members, by the type that declares them.
s/\bPodmanSandboxRunner\.\(OomKills\|SetMachineFlag\)\b/SandboxRunner.\1/g

# A runner's workspace machines are SandboxRunner.Machines (only runners are named so: an engine client's Containers stays).
s/\(runner\|Runner(host)\|\brestarted\|\bretagged\|\bold\|\bfirst\)\.Containers\./\1.Machines./g

# The egress sockets take their placement; the folder Podman binds is the container placement's.
s/new EgressSockets(Options\.Create(settings), /new EgressSockets(Options.Create(settings), new ContainerEgressPlacement(settings), /g
s/new EgressSockets(settings, /new EgressSockets(settings, new ContainerEgressPlacement(settings.Value), /g
s/\.Egress\.HostFolder(/.Placement.HostFolder(/g
s/\brig\.Sockets\.HostFolder(/((ContainerEgressPlacement)rig.Sockets.Placement).HostFolder(/g

# The general renames.
s/\bWorkspaceContainers\b/WorkspaceMachines/g
s/\bPodmanSandboxRunner\b/ContainerSandboxRunner/g
