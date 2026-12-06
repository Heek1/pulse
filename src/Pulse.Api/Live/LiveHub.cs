using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Data;

namespace Pulse.Api.Live;

/// <summary>
/// The live hub (decision 0027). A signed-in dashboard user watches projects
/// they belong to and is told, at most four times a second, which traces got
/// new spans; the client then reads them through the query API.
/// </summary>
[Authorize(Policy = AuthServiceCollectionExtensions.DashboardPolicy)]
internal sealed class LiveHub(PulseDbContext db, LiveConnections connections) : Hub
{
    public const string Path = "/hubs/live";

    /// <summary>The client method that receives a <see cref="Core.Live.LiveUpdate"/>.</summary>
    public const string TracesMethod = "traces";

    public override async Task OnConnectedAsync()
    {
        if (!connections.TryAdd(Context))
        {
            throw new HubException($"At most {LiveConnections.MaxPerUser} live connections per user; close another tab.");
        }

        await base.OnConnectedAsync();
    }

    /// <summary>Starts sending the project's updates to this connection.</summary>
    public async Task Watch(Guid projectId)
    {
        var user = Context.User ?? throw new HubException("Sign in to watch a project.");
        // Missing and forbidden look the same, as in the query API.
        if (projectId == Guid.Empty || await TenantAccess.ProjectRoleAsync(db, user, projectId, Context.ConnectionAborted) is null)
        {
            throw new HubException("Project not found.");
        }

        if (!connections.TryWatch(Context.ConnectionId, projectId))
        {
            throw new HubException($"A connection can watch at most {LiveConnections.MaxWatches} projects.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, LiveConnections.Group(projectId), Context.ConnectionAborted);
    }

    /// <summary>Stops sending the project's updates to this connection.</summary>
    public async Task Unwatch(Guid projectId)
    {
        connections.Unwatch(Context.ConnectionId, projectId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, LiveConnections.Group(projectId), Context.ConnectionAborted);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }
}
