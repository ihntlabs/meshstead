
namespace Porchlight.Web.Setup;

/// <summary>Guards against two concurrent first-run setups: only one insert of this id can succeed.</summary>
public sealed class SetupLock
{
    public string Id { get; set; } = "setup";
}
