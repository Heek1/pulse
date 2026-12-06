using Microsoft.AspNetCore.SignalR;
using Pulse.Api.Auth;

namespace Pulse.Api.Live;

/// <summary>
/// The live connections of this API instance (decision 0027): who holds them,
/// which projects each watches, and when each must re-authenticate.
/// </summary>
internal sealed class LiveConnections(TimeProvider time) : IDisposable
{
    /// <summary>Connections one user may hold on one instance (tabs, windows).</summary>
    public const int MaxPerUser = 8;

    /// <summary>Projects one connection may watch.</summary>
    public const int MaxWatches = 4;

    /// <summary>A connection is closed this long after it opened; the client reconnects and is checked again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> _perUser = [];
    private readonly Dictionary<Guid, int> _watchers = [];

    /// <summary>The SignalR group of a project's watchers.</summary>
    public static string Group(Guid projectId) => $"project:{projectId:N}";

    /// <summary>Registers a new connection, unless its user already holds <see cref="MaxPerUser"/>.</summary>
    public bool TryAdd(HubCallerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var userId = DashboardClaims.SignedInUserId(context.User ?? throw new InvalidOperationException("The hub requires a signed-in user."));
        lock (_lock)
        {
            var held = _perUser.GetValueOrDefault(userId);
            if (held >= MaxPerUser || _connections.ContainsKey(context.ConnectionId))
            {
                return false;
            }

            _perUser[userId] = held + 1;
            var closing = time.CreateTimer(static state => ((HubCallerContext)state!).Abort(), context, Lifetime, Timeout.InfiniteTimeSpan);
            _connections.Add(context.ConnectionId, new Connection(userId, closing));
            return true;
        }
    }

    /// <summary>Adds a project to a connection's watch list, unless the list is full.</summary>
    public bool TryWatch(string connectionId, Guid projectId)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var connection))
            {
                return false;
            }

            if (connection.Projects.Contains(projectId))
            {
                return true;
            }

            if (connection.Projects.Count >= MaxWatches)
            {
                return false;
            }

            connection.Projects.Add(projectId);
            _watchers[projectId] = _watchers.GetValueOrDefault(projectId) + 1;
            return true;
        }
    }

    public void Unwatch(string connectionId, Guid projectId)
    {
        lock (_lock)
        {
            if (_connections.TryGetValue(connectionId, out var connection) && connection.Projects.Remove(projectId))
            {
                Release(projectId);
            }
        }
    }

    public void Remove(string connectionId)
    {
        lock (_lock)
        {
            if (!_connections.Remove(connectionId, out var connection))
            {
                return;
            }

            connection.Closing.Dispose();
            foreach (var projectId in connection.Projects)
            {
                Release(projectId);
            }

            if (_perUser[connection.UserId] <= 1)
            {
                _perUser.Remove(connection.UserId);
            }
            else
            {
                _perUser[connection.UserId]--;
            }
        }
    }

    /// <summary>Whether any connection on this instance watches the project.</summary>
    public bool IsWatched(Guid projectId)
    {
        lock (_lock)
        {
            return _watchers.ContainsKey(projectId);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var connection in _connections.Values)
            {
                connection.Closing.Dispose();
            }

            _connections.Clear();
        }
    }

    private void Release(Guid projectId)
    {
        if (_watchers[projectId] <= 1)
        {
            _watchers.Remove(projectId);
        }
        else
        {
            _watchers[projectId]--;
        }
    }

    private sealed record Connection(Guid UserId, ITimer Closing)
    {
        public HashSet<Guid> Projects { get; } = [];
    }
}
