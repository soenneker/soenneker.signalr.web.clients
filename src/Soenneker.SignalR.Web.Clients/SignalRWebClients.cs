using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.SignalR.Web.Client;
using Soenneker.SignalR.Web.Client.Options;
using Soenneker.SignalR.Web.Clients.Abstract;

namespace Soenneker.SignalR.Web.Clients;

public sealed class SignalRWebClients : ISignalRWebClients
{
    private static readonly SignalRWebClientsOptions _defaults = new();
    private string? _singleId;
    private ClientEntry? _single;
    private readonly Dictionary<string, ClientEntry> _clients = new(StringComparer.Ordinal);
    private readonly int _capacity;
    private readonly bool _rejectConflicts;
    private bool _disposed;
    private Task? _disposal;

    public SignalRWebClients() : this(_defaults) { }

    public SignalRWebClients(SignalRWebClientsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Capacity, 1);
        _capacity = options.Capacity;
        _rejectConflicts = options.RejectConfigurationConflicts;
    }

    public ValueTask<SignalRWebClient> Get(string id, SignalRWebClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Registered identifiers were already validated. Keep removal waits and registration on the asynchronous path.
        if (options is null && id is not null && !cancellationToken.IsCancellationRequested)
        {
            lock (_clients)
            {
                if (!_disposed && TryGetEntry(id, out ClientEntry? entry) && entry.Removal is null)
                    return new ValueTask<SignalRWebClient>(entry.Client);
            }
        }

        return GetCore(id, options, cancellationToken);
    }

    private async ValueTask<SignalRWebClient> GetCore(string? id, SignalRWebClientOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task removing;
            lock (_clients)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (TryGetEntry(id, out ClientEntry? entry))
                {
                    if (entry.Removal == null)
                    {
                        if (options != null && _rejectConflicts && !entry.Configuration.Equals(options))
                            throw new InvalidOperationException("This identifier is registered with different options. Remove it before changing configuration, or use a separate tenant/user identifier.");
                        return entry.Client;
                    }
                    removing = entry.Removal;
                }
                else
                {
                    ArgumentNullException.ThrowIfNull(options);
                    if ((_single is null ? _clients.Count : 1) >= _capacity) throw new InvalidOperationException("The SignalR client collection is at capacity. Remove an unused client before adding another.");
                    var configuration = (SignalRWebClientOptions)options.Clone();
                    var client = new SignalRWebClient(configuration);
                    AddEntry(id, new ClientEntry(client, configuration));
                    return client;
                }
            }
            await removing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // The private dictionary also serves as the lock. Keep one registration inline until a second identifier is added.
    private bool TryGetEntry(string id, [NotNullWhen(true)] out ClientEntry? entry)
    {
        if (_single is null)
            return _clients.TryGetValue(id, out entry);

        entry = id == _singleId ? _single : null;
        return entry is not null;
    }

    private void AddEntry(string id, ClientEntry entry)
    {
        if (_clients.Count == 0)
        {
            if (_single is null)
            {
                _singleId = id;
                _single = entry;
                return;
            }

            _clients.Add(_singleId!, _single);
            _singleId = null;
            _single = null;
        }

        _clients.Add(id, entry);
    }

    public async ValueTask<bool> Remove(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Task removal;
        bool owner;
        lock (_clients)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!TryGetEntry(id, out ClientEntry? entry)) return false;
            owner = entry.Removal == null;
            removal = BeginRemove(id, entry);
        }
        await removal.ConfigureAwait(false);
        return owner;
    }

    private Task BeginRemove(string id, ClientEntry entry) => entry.Removal ??= ScheduleRemoval(id, entry);

    private Task ScheduleRemoval(string id, ClientEntry entry) => Task.Run(async () =>
    {
        try { await entry.Client.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            lock (_clients)
            {
                if (ReferenceEquals(_single, entry))
                {
                    _single = null;
                    _singleId = null;
                }
                else if (_clients.TryGetValue(id, out ClientEntry? current) && ReferenceEquals(current, entry))
                    _clients.Remove(id);
            }
        }
    });

    public ValueTask DisposeAsync()
    {
        lock (_clients)
        {
            if (_disposal != null) return new ValueTask(_disposal);
            _disposed = true;
            if (_clients.Count == 0)
            {
                _disposal = _single is null ? Task.CompletedTask : BeginRemove(_singleId!, _single);
                return new ValueTask(_disposal);
            }

            var removals = new Task[_clients.Count];
            int index = 0;
            foreach (var pair in _clients)
                removals[index++] = BeginRemove(pair.Key, pair.Value);

            _disposal = Task.WhenAll(removals);
            return new ValueTask(_disposal);
        }
    }
}
