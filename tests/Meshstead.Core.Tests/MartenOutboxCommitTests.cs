using System.Reflection;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Marten;

namespace Meshstead.Core.Tests;

public sealed class MartenOutboxCommitTests
{
    private static IDocumentSession CreateSessionProxy(List<string> events)
    {
        var proxy = DispatchProxy.Create<IDocumentSession, RecordingSessionProxy>();
        ((RecordingSessionProxy)(object)proxy).Events = events;
        return proxy;
    }

    private static IMartenOutbox CreateOutboxProxy(List<string> events, IDocumentSession expectedSession)
    {
        var proxy = DispatchProxy.Create<IMartenOutbox, RecordingOutboxProxy>();
        var recorder = (RecordingOutboxProxy)(object)proxy;
        recorder.Events = events;
        recorder.ExpectedSession = expectedSession;
        return proxy;
    }

    [Fact]
    public async Task throws_when_service_scope_factory_is_missing()
    {
        var events = new List<string>();
        var session = CreateSessionProxy(events);
        var services = new EmptyServiceProvider();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            MartenOutboxCommit.CommitWithMessagesAsync(services, session, ["msg"], CancellationToken.None));
    }

    [Fact]
    public async Task throws_when_marten_outbox_is_not_registered()
    {
        var events = new List<string>();
        var session = CreateSessionProxy(events);
        using var provider = new ServiceCollection().BuildServiceProvider();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            MartenOutboxCommit.CommitWithMessagesAsync(provider, session, ["msg"], CancellationToken.None));

        events.ShouldBeEmpty();
    }

    [Fact]
    public async Task enrolls_publishes_saves_then_disposes_scope()
    {
        var events = new List<string>();
        var session = CreateSessionProxy(events);
        var outbox = CreateOutboxProxy(events, session);
        var trackingScopeFactory = new TrackingScopeFactory(outbox, events);

        await MartenOutboxCommit.CommitWithMessagesAsync(
            trackingScopeFactory,
            session,
            ["first", "second"],
            CancellationToken.None);

        events.ShouldBe([
            "enroll",
            "publish:first",
            "publish:second",
            "save",
            "dispose",
        ]);
    }

    [Fact]
    public async Task enroll_disposes_scope_when_outbox_resolution_fails()
    {
        var events = new List<string>();
        var session = CreateSessionProxy(events);
        var trackingScopeFactory = new TrackingScopeFactory(outbox: null, events);

        Should.Throw<InvalidOperationException>(() => MartenOutboxCommit.Enroll(trackingScopeFactory, session));
        events.ShouldBe(["dispose"]);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class TrackingScopeFactory(IMartenOutbox? outbox, List<string> events) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new TrackingScope(outbox, events);
    }

    private sealed class TrackingScope(IMartenOutbox? outbox, List<string> events) : IServiceScope, IAsyncDisposable, IServiceProvider
    {
        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IMartenOutbox) ? outbox : null;

        public void Dispose() => events.Add("dispose");

        public ValueTask DisposeAsync()
        {
            events.Add("dispose");
            return ValueTask.CompletedTask;
        }
    }

    private class RecordingSessionProxy : DispatchProxy
    {
        public List<string> Events { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDocumentSession.SaveChangesAsync))
            {
                Events.Add("save");
                return Task.CompletedTask;
            }
            throw new NotSupportedException($"Unexpected IDocumentSession call: {targetMethod?.Name}");
        }
    }

    private class RecordingOutboxProxy : DispatchProxy
    {
        public List<string> Events { get; set; } = [];
        public IDocumentSession? ExpectedSession { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IMartenOutbox.Enroll):
                    args![0].ShouldBeSameAs(ExpectedSession);
                    Events.Add("enroll");
                    return null;
                case nameof(IMartenOutbox.PublishAsync):
                    Events.Add($"publish:{args![0]}");
                    return ValueTask.CompletedTask;
                default:
                    throw new NotSupportedException($"Unexpected IMartenOutbox call: {targetMethod?.Name}");
            }
        }
    }
}
