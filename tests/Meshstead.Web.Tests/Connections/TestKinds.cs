using Meshstead.Connections;

namespace Meshstead.Web.Tests.Connections;

/// <summary>Test-only: a kind that asks for an address, as a service on the person's own network does. Never registered with the host.</summary>
internal sealed class TestAddressKind : IConnectionKind
{
    public string Id => "test_address";
    public string DisplayName => "Address service";
    public string SecretLabel => "Access token";
    public string SecretHelp => "Make a token in the service.";
    public string? HelpUrl => null;
    public IReadOnlyList<string> Hosts => [];
    public string? AddressLabel => "Address";
    public string? AddressHelp => "Where you open it.";
    public ConnectionAuth Auth => ConnectionAuth.Bearer;
    public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("Home", null));
}

/// <summary>Test-only: a kind with catalog hosts, as a hosted service has. Never registered with the host.</summary>
internal sealed class TestCatalogKind(params string[] hosts) : IConnectionKind
{
    public TestCatalogKind() : this("api.catalog.example") { }

    public string Id => "test_catalog";
    public string DisplayName => "Catalog service";
    public string SecretLabel => "API token";
    public string SecretHelp => "Make a token in the service.";
    public string? HelpUrl => null;
    public IReadOnlyList<string> Hosts => hosts;
    public string? AddressLabel => null;
    public string? AddressHelp => null;
    public ConnectionAuth Auth => ConnectionAuth.Bearer;
    public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("person@example.test", null));
}

/// <summary>Test-only: a kind that is neither: catalog hosts and an address field both. A plugin bringing it stops the host.</summary>
internal sealed class TestBothKind : IConnectionKind
{
    public string Id => "test_both";
    public string DisplayName => "Both";
    public string SecretLabel => "Token";
    public string SecretHelp => "Make one.";
    public string? HelpUrl => null;
    public IReadOnlyList<string> Hosts => ["api.catalog.example"];
    public string? AddressLabel => "Address";
    public string? AddressHelp => "Where.";
    public ConnectionAuth Auth => ConnectionAuth.Bearer;
    public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("x", null));
}

/// <summary>Test-only: a kind that is neither: no catalog hosts and no address field. A plugin bringing it stops the host.</summary>
internal sealed class TestNeitherKind : IConnectionKind
{
    public string Id => "test_neither";
    public string DisplayName => "Neither";
    public string SecretLabel => "Token";
    public string SecretHelp => "Make one.";
    public string? HelpUrl => null;
    public IReadOnlyList<string> Hosts => [];
    public string? AddressLabel => null;
    public string? AddressHelp => null;
    public ConnectionAuth Auth => ConnectionAuth.Bearer;
    public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("x", null));
}

/// <summary>Test-only: another type that takes <see cref="TestAddressKind"/>'s id. Registering both stops the host.</summary>
internal sealed class TestAddressKindTwin : IConnectionKind
{
    public string Id => "test_address";
    public string DisplayName => "Address service, again";
    public string SecretLabel => "Access token";
    public string SecretHelp => "Make a token in the service.";
    public string? HelpUrl => null;
    public IReadOnlyList<string> Hosts => [];
    public string? AddressLabel => "Address";
    public string? AddressHelp => "Where you open it.";
    public ConnectionAuth Auth => ConnectionAuth.Bearer;
    public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => Task.FromResult(new ConnectionCheck("Home", null));
}
