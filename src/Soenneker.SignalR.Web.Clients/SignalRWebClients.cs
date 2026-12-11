using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.SignalR.Web.Client;
using Soenneker.SignalR.Web.Client.Options;
using Soenneker.SignalR.Web.Clients.Abstract;

namespace Soenneker.SignalR.Web.Clients;

public sealed class SignalRWebClients : ISignalRWebClients
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ClientEntry> _clients = new(StringComparer.Ordinal);
    private readonly int _capacity;
    private readonly bool _rejectConflicts;
    private bool _disposed;
    private Task? _disposal;

    public SignalRWebClients() : this(new SignalRWebClientsOptions()) { }

    public SignalRWebClients(SignalRWebClientsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Capacity, 1);
        _capacity = options.Capacity;
        _rejectConflicts = options.RejectConfigurationConflicts;
    }

    public ValueTask<SignalRWebClient> Get(string id, SignalRWebClientOptions? options = null, CancellationToken cancellationToken = default) =>
        GetCore(id, options, cancellationToken, waitForRemoval: true);

    private async ValueTask<SignalRWebClient> GetCore(string id, SignalRWebClientOptions? options, CancellationToken cancellationToken, bool waitForRemoval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task removing;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_clients.TryGetValue(id, out ClientEntry? entry))
                {
                    if (entry.Removal == null)
                    {
                        if (options != null && _rejectConflicts && !entry.Configuration.Equals(options))
                            throw new InvalidOperationException("This identifier is registered with different options. Remove it before changing configuration, or use a separate tenant/user identifier.");
                        return entry.Client;
                    }
                    if (!waitForRemoval) throw new InvalidOperationException("Client removal is in progress. Await Get instead.");
                    removing = entry.Removal;
                }
                else
                {
                    ArgumentNullException.ThrowIfNull(options);
                    if (_clients.Count >= _capacity) throw new InvalidOperationException("The SignalR client collection is at capacity. Remove an unused client before adding another.");
                    var configuration = (SignalRWebClientOptions)options.Clone();
                    var client = new SignalRWebClient(configuration);
                    _clients.Add(id, new ClientEntry(client, configuration));
                    return client;
                }
            }
            await removing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [Obsolete("Use await Get to avoid blocking during client removal.")]
    public SignalRWebClient GetSync(string id, SignalRWebClientOptions? options = null, CancellationToken cancellationToken = default) =>
        GetCore(id, options, cancellationToken, waitForRemoval: !OperatingSystem.IsBrowser()).AsTask().GetAwaiter().GetResult();

    public async ValueTask<bool> Remove(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Task removal;
        bool owner;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_clients.TryGetValue(id, out ClientEntry? entry)) return false;
            owner = entry.Removal == null;
            removal = BeginRemove(id, entry);
        }
        await removal.ConfigureAwait(false);
        return owner;
    }

    private Task BeginRemove(string id, ClientEntry entry) => entry.Removal ??= Task.Run(async () =>
    {
        try { await entry.Client.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            lock (_gate)
                if (_clients.TryGetValue(id, out ClientEntry? current) && ReferenceEquals(current, entry)) _clients.Remove(id);
        }
    });

    [Obsolete("Use await Remove to avoid blocking during client removal.")]
    public void RemoveSync(string id)
    {
        if (OperatingSystem.IsBrowser()) throw new PlatformNotSupportedException("Await Remove in browser applications.");
        Remove(id).AsTask().GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal != null) return new ValueTask(_disposal);
            _disposed = true;
            _disposal = Task.WhenAll(_clients.Select(pair => BeginRemove(pair.Key, pair.Value)).ToArray());
            return new ValueTask(_disposal);
        }
    }

    [Obsolete("Use await DisposeAsync or await using to avoid blocking during shutdown.")]
    public void Dispose()
    {
        var disposal = DisposeAsync();
        if (OperatingSystem.IsBrowser() && !disposal.IsCompleted)
            throw new PlatformNotSupportedException("Cleanup is in progress. Await DisposeAsync in browser applications.");
        disposal.AsTask().GetAwaiter().GetResult();
    }
}
