using Curitor.Core.Abstractions;
using Curitor.Data;
using Curitor.Identity;
using Curitor.Multiplayer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace Curitor.SessionService;

public sealed class HandshakeDto
{
    public uint ProductId { get; set; }
    public int ProtocolVersion { get; set; }
    /// <summary>Hexadecimal catalog hash.</summary>
    public string CatalogHash { get; set; }

    public bool TryToRequest(out HandshakeRequest request)
    {
        request = default;
        if (ProtocolVersion < 0 || ProtocolVersion > ushort.MaxValue) return false;
        if (!ulong.TryParse((CatalogHash ?? "").Replace("0x", "", StringComparison.OrdinalIgnoreCase), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var catalog)) return false;
        request = new HandshakeRequest(ProductId, (ushort)ProtocolVersion, catalog);
        return true;
    }
}

public sealed class CreateLobbyDto
{
    public string Name { get; set; }
    public int MaxPlayers { get; set; }
    public bool IsPrivate { get; set; }
    public HandshakeDto Handshake { get; set; }
}

public sealed class JoinLobbyDto
{
    public string JoinCode { get; set; }
    public HandshakeDto Handshake { get; set; }
}

public sealed class LeaveDto
{
    public string RelayToken { get; set; }
}

public sealed class AllocateDto
{
    public string SessionId { get; set; }
    public string RelayToken { get; set; }
}

/// <summary>A started service: HTTP API plus UDP relay. Dispose to stop both.</summary>
public sealed class RunningService : IAsyncDisposable
{
    public WebApplication App { get; init; }
    public UdpRelay Relay { get; init; }
    public RelayRouter Router { get; init; }
    public LobbyDirectory Directory { get; init; }
    public ServiceMetrics Metrics { get; init; }
    public ChatService Chat { get; init; }
    public IdentityService Identity { get; init; }
    public SaveService Saves { get; init; }
    public string BaseUrl { get; init; }
    public int RelayPort => Relay.Port;
    internal Timer Sweeper { get; init; }

    public async ValueTask DisposeAsync()
    {
        Sweeper?.Dispose();
        Relay.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

public static class ServiceHost
{
    /// <param name="installers">Own <see cref="IModuleInstaller"/>s that register an <see cref="IAuthenticator"/> (select it with auth.authenticator = its StableId).</param>
    /// <param name="saveBackend">Replaces the file backend of the save service (ISaveBackend extension point).</param>
    /// <param name="deviceTokenStore">Replaces the file store of the device-token reference authenticator (IDeviceTokenStore extension point).</param>
    public static async Task<RunningService> StartAsync(ServiceConfig config, TimeProvider time = null, IGameServerAllocator allocator = null, Func<string> codeGenerator = null,
        IEnumerable<IModuleInstaller> installers = null, ISaveBackend saveBackend = null, IDeviceTokenStore deviceTokenStore = null)
    {
        var errors = config.Validate();
        if (errors.Count > 0) throw new InvalidOperationException("server-config.json is not usable:\n- " + string.Join("\n- ", errors));
        time ??= TimeProvider.System;
        var s = config.Service;
        var metrics = new ServiceMetrics();
        var router = new RelayRouter(new RelayLimits { MaxPacketBytes = s.RelayMaxPacketBytes, PacketsPerSecond = s.RelayPacketsPerSecond, BurstPackets = s.RelayBurstPackets }, metrics);
        var relay = new UdpRelay(router, s.BindAddress, s.RelayPort);
        var directory = new LobbyDirectory(config, time, router, codeGenerator);
        var pool = allocator as StaticPoolAllocator ?? (allocator == null ? new StaticPoolAllocator(s.AllocationPool) : null);
        allocator ??= pool;
        var allocations = new Dictionary<string, GameServerAllocation>();
        var allocLock = new object();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.UseUrls("http://" + s.BindAddress + ":" + s.HttpPort);
        var app = builder.Build();
        var log = app.Logger;
        var started = time.GetTimestamp();

        // Identity and saves. The file backend does no I/O until the first write; with auth off there is no authenticator and no store at all.
        saveBackend ??= new FileSaveBackend(s.DataFolder);
        IAuthenticator authenticator = null;
        if (config.Auth.Enabled)
        {
            string wanted = config.Auth.Authenticator.Trim();
            var authenticatorId = string.Equals(wanted, "device-token", StringComparison.OrdinalIgnoreCase) ? IdentitySettings.DefaultAuthenticatorId : new StableId(wanted);
            var registry = new ModuleRegistry();
            if (authenticatorId == IdentitySettings.DefaultAuthenticatorId)
            {
                var install = new DeviceTokenAuthenticatorInstaller(new IdentitySettings(authenticatorId, tokenLifetimeSeconds: config.Auth.TokenLifetimeSeconds),
                    deviceTokenStore ?? new FileDeviceTokenStore(s.DataFolder), new SecureRandom(), new WallClock(time)).Install(registry);
                if (install.IsFailure) throw new InvalidOperationException(install.Error.Message);
            }
            foreach (var installer in installers ?? Array.Empty<IModuleInstaller>())
            {
                var r = installer.Install(registry);
                if (r.IsFailure) throw new InvalidOperationException("An identity installer failed: " + r.Error.Message);
            }
            if (!registry.Strategies<IAuthenticator>().TryGet(authenticatorId, out authenticator))
                throw new InvalidOperationException("auth.authenticator '" + wanted + "' is not registered. Register your IAuthenticator with an IModuleInstaller (pass it to ServiceHost.StartAsync) or use \"device-token\".");
        }
        var identity = new IdentityService(config.Auth, authenticator, saveBackend, metrics, time);
        var saves = new SaveService(config.Saves, saveBackend, metrics, time);

        var chat = new ChatService(config.Chat, directory, metrics, time, log);
        directory.LobbyClosed += chat.OnLobbyClosed;
        directory.LobbyClosed += sessionId =>
        {
            GameServerAllocation a;
            lock (allocLock) { if (!allocations.Remove(sessionId, out a)) return; }
            _ = allocator.ReleaseAsync(a.AllocationId, CancellationToken.None);
        };

        app.MapGet("/health", () => Results.Json(new { status = "ok", uptimeSeconds = (int)time.GetElapsedTime(started).TotalSeconds, product = config.ProductId, region = config.RegionLabel }));

        app.MapPost("/lobbies", (CreateLobbyDto body) =>
        {
            if (body?.Handshake == null || !body.Handshake.TryToRequest(out var hs)) return BadRequest("svc.request.handshake", "The handshake needs productId, protocolVersion and a hexadecimal catalogHash.");
            var r = directory.Create(body.Name, body.MaxPlayers, body.IsPrivate, hs);
            return r.IsSuccess ? Results.Json(Ticket(r.Value, config, relay)) : Reject(r.Error);
        });

        app.MapPost("/lobbies/join", (JoinLobbyDto body) =>
        {
            if (body?.Handshake == null || !body.Handshake.TryToRequest(out var hs)) return BadRequest("svc.request.handshake", "The handshake needs productId, protocolVersion and a hexadecimal catalogHash.");
            var r = directory.Join(body.JoinCode, hs);
            return r.IsSuccess ? Results.Json(Ticket(r.Value, config, relay)) : Reject(r.Error);
        });

        app.MapPost("/lobbies/{sessionId}/leave", (string sessionId, LeaveDto body) =>
        {
            var r = directory.Leave(sessionId, body?.RelayToken);
            return r.IsSuccess ? Results.NoContent() : Reject(r.Error);
        });

        app.MapGet("/lobbies", (uint? productId) => Results.Json(directory.List(productId)));

        app.MapPost("/allocations", async (AllocateDto body, CancellationToken ct) =>
        {
            if (body == null || !directory.IsHost(body.SessionId, body.RelayToken))
                return Reject(new Error("svc.alloc.not_host", "Only the host of a lobby may request a game server. Send the sessionId and the host's relayToken."));
            lock (allocLock) { if (allocations.TryGetValue(body.SessionId, out var existing)) return Results.Json(existing); }
            var r = await allocator.AllocateAsync(new AllocationRequest(body.SessionId, config.ProductHash, config.RegionLabel), ct);
            if (r.IsFailure) return Reject(r.Error);
            lock (allocLock) allocations[body.SessionId] = r.Value;
            return Results.Json(r.Value);
        });

        app.MapPost("/chat/{sessionId}/messages", (string sessionId, HttpRequest req, ChatSendDto body = null) =>
        {
            body ??= new ChatSendDto();
            body.RelayToken ??= req.Headers[RelayTokenHeader].FirstOrDefault();
            var r = chat.Send(sessionId, body);
            return r.IsSuccess ? Results.Json(ChatJson(r.Value)) : Reject(r.Error);
        });

        app.MapGet("/chat/{sessionId}/messages", async (string sessionId, long? after, int? limit, int? waitSeconds, HttpRequest req, CancellationToken ct) =>
        {
            var r = await chat.ReceiveAsync(sessionId, req.Headers[RelayTokenHeader].FirstOrDefault(), after ?? 0, limit ?? 50, waitSeconds ?? 0, ct);
            if (r.IsFailure) return Reject(r.Error);
            var list = r.Value;
            return Results.Json(new { messages = list.Select(ChatJson).ToList(), last = list.Count > 0 ? list[list.Count - 1].Id : after ?? 0 });
        });

        app.MapPost("/chat/{sessionId}/reports", (string sessionId, HttpRequest req, ChatReportDto body = null) =>
        {
            body ??= new ChatReportDto();
            body.RelayToken ??= req.Headers[RelayTokenHeader].FirstOrDefault();
            var r = chat.Report(sessionId, body);
            return r.IsSuccess ? Results.NoContent() : Reject(r.Error);
        });

        // Identity: the reference device-token routes. Off (404 with a hint) unless auth.authenticator is set.
        app.MapPost("/devices", async (HttpContext ctx) =>
        {
            var r = await identity.IssueAsync(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", ctx.RequestAborted);
            if (r.IsFailure) return Reject(r.Error);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { playerId = r.Value.Player.Value, scheme = r.Value.Credential.Scheme, token = r.Value.Credential.Value }, statusCode: StatusCodes.Status201Created);
        });

        app.MapDelete("/devices/me", async (HttpContext ctx) =>
        {
            var who = await identity.AuthenticateAsync(ctx.Request, ctx.RequestAborted);
            if (who.IsFailure) return Reject(who.Error);
            var r = await identity.DeleteMeAsync(who.Value, ctx.RequestAborted);
            return r.IsSuccess ? Results.NoContent() : Reject(r.Error);
        });

        // Saves: off (404 with a hint, no state, no files) unless saves.enabled. All work on the IdentityId from the authenticator.
        async Task<(IdentityId Player, IResult Failure)> SaveAuth(HttpContext ctx)
        {
            if (!saves.Enabled) return (default, Reject(SaveService.DisabledError()));
            var who = await identity.AuthenticateAsync(ctx.Request, ctx.RequestAborted);
            return who.IsSuccess ? (who.Value, null) : (default, Reject(who.Error));
        }

        app.MapGet("/saves", async (HttpContext ctx) =>
        {
            var (player, failure) = await SaveAuth(ctx);
            if (failure != null) return failure;
            var r = await saves.ListAsync(player, ctx.RequestAborted);
            return r.IsSuccess
                ? Results.Json(new { slots = r.Value.Select(i => new { slot = i.Slot, revision = i.Revision, schemaVersion = i.SchemaVersion, savedAtUnixMs = i.SavedAtUnixMs, bytes = i.PayloadBytes }).ToList() })
                : Reject(r.Error);
        });

        app.MapGet("/saves/{slot}", async (string slot, HttpContext ctx) =>
        {
            var (player, failure) = await SaveAuth(ctx);
            if (failure != null) return failure;
            var r = await saves.GetAsync(player, slot, ctx.RequestAborted);
            if (r.IsFailure) return Reject(r.Error);
            ctx.Response.Headers.ETag = "\"" + r.Value.Revision + "\"";
            var d = r.Value.Document;
            return Results.Json(new { slot, revision = r.Value.Revision, schemaVersion = d.SchemaVersion, payload = d.Payload, savedAtUnixMs = d.SavedAtUnixMs });
        });

        app.MapPut("/saves/{slot}", async (string slot, HttpContext ctx) =>
        {
            var (player, failure) = await SaveAuth(ctx);
            if (failure != null) return failure;
            var revision = SaveService.ParseRevision(ctx.Request.Headers.IfMatch.ToString());
            if (revision.IsFailure) { metrics.SaveRejected(); return Reject(revision.Error); }
            var (body, tooLarge) = await ReadBody(ctx.Request, saves.MaxBodyBytes, ctx.RequestAborted);
            var r = await saves.PutAsync(player, slot, revision.Value, body, tooLarge, ctx.RequestAborted);
            if (r.IsFailure) return Reject(r.Error);
            ctx.Response.Headers.ETag = "\"" + r.Value + "\"";
            return Results.Json(new { slot, revision = r.Value });
        });

        app.MapDelete("/saves/{slot}", async (string slot, HttpContext ctx) =>
        {
            var (player, failure) = await SaveAuth(ctx);
            if (failure != null) return failure;
            var r = await saves.DeleteAsync(player, slot, ctx.RequestAborted);
            return r.IsSuccess ? Results.NoContent() : Reject(r.Error);
        });

        app.MapGet("/metrics", () => Results.Json(new
        {
            savesWritten = metrics.SavesWritten,
            savesRejected = metrics.SavesRejected,
            devicesIssued = metrics.DevicesIssued,
            chatSent = metrics.ChatSent,
            chatRejected = metrics.ChatRejected,
            chatReports = metrics.ChatReports,
            players = directory.PlayerCount,
            lobbies = directory.LobbyCount,
            relayBytes = metrics.RelayBytes,
            relayPacketsForwarded = metrics.RelayForwarded,
            relayBinds = metrics.RelayBinds,
            droppedOversize = metrics.DroppedOversize,
            droppedRateLimited = metrics.DroppedRateLimited,
            droppedUnknown = metrics.DroppedUnknown,
            droppedMalformed = metrics.DroppedMalformed,
            allocationsActive = pool?.Active ?? 0
        }));

        await app.StartAsync();
        relay.Start();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.First();
        log.LogInformation("Session service for '{Product}' listening on {Url}, relay on UDP {Port}.", config.ProductId, address, relay.Port);
        var sweeper = new Timer(_ => directory.SweepExpired(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        return new RunningService { App = app, Relay = relay, Router = router, Directory = directory, Metrics = metrics, Chat = chat, Identity = identity, Saves = saves, BaseUrl = address.Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1"), Sweeper = sweeper };
    }

    private static object Ticket(LobbyTicket t, ServiceConfig config, UdpRelay relay) => new
    {
        t.SessionId,
        t.JoinCode,
        t.Slot,
        t.RelayToken,
        t.ExpiresAtUnix,
        Relay = new { Host = config.Service.RelayPublicHost, Port = config.Service.RelayPublicPort > 0 ? config.Service.RelayPublicPort : relay.Port }
    };

    private const string RelayTokenHeader = "X-Relay-Token";

    private static object ChatJson(Curitor.Chat.ChatMessage m) => new
    {
        id = m.Id,
        sender = new { id = m.Sender.Id, displayName = m.Sender.DisplayName },
        text = m.Text,
        quickId = m.IsQuick ? m.QuickId.Value : null,
        clientMessageId = m.ClientMessageId,
        tick = m.Tick
    };

    private static IResult BadRequest(string code, string message) =>
        Results.Json(new { error = new { code, message } }, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<(byte[] Body, bool TooLarge)> ReadBody(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength > max) return (null, true);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > max) return (null, true);
            ms.Write(buffer, 0, n);
        }
        return (ms.ToArray(), false);
    }

    /// <summary>HTTP status of the identity and save codes (the port's <see cref="SaveErrors"/> and the service's own). Null for other codes.</summary>
    private static int? IdentityStatus(string code) => code switch
    {
        IdentityErrors.Missing or IdentityErrors.Invalid or IdentityErrors.Expired => StatusCodes.Status401Unauthorized,
        IdentityErrors.Unavailable => StatusCodes.Status503ServiceUnavailable,
        ServiceAuthErrors.Disabled or SaveServiceErrors.Disabled or SaveErrors.NotFound => StatusCodes.Status404NotFound,
        ServiceAuthErrors.Rate or SaveServiceErrors.Rate => StatusCodes.Status429TooManyRequests,
        SaveServiceErrors.Conflict or SaveErrors.FutureVersion => StatusCodes.Status409Conflict,
        SaveServiceErrors.TooLarge => StatusCodes.Status413PayloadTooLarge,
        SaveServiceErrors.SlotLimit => StatusCodes.Status422UnprocessableEntity,
        SaveServiceErrors.SlotInvalid or SaveServiceErrors.RevisionInvalid or SaveErrors.PayloadInvalid => StatusCodes.Status400BadRequest,
        SaveErrors.IoFailure or SaveErrors.Cancelled => StatusCodes.Status503ServiceUnavailable,
        SaveErrors.Truncated or SaveErrors.ChecksumMismatch or SaveErrors.MigrationMissing or SaveErrors.MigrationFailed => StatusCodes.Status500InternalServerError,
        _ => null
    };

    private static IResult Reject(Error error)
    {
        int status = IdentityStatus(error.Code) ?? error.Code switch
        {
            "svc.lobby.code_unknown" or "svc.lobby.not_member" or "chat.disabled" or "chat.message.unknown" => StatusCodes.Status404NotFound,
            "chat.not_member" => StatusCodes.Status403Forbidden,
            "chat.rate" => StatusCodes.Status429TooManyRequests,
            "chat.too_long" or "chat.filtered" or "chat.empty" or "chat.invalid" or "chat.quick.unknown" => StatusCodes.Status400BadRequest,
            "chat.duplicate" => StatusCodes.Status409Conflict,
            "svc.alloc.exhausted" or "svc.alloc.no_pool" or "svc.lobby.limit" => StatusCodes.Status503ServiceUnavailable,
            "svc.alloc.not_host" => StatusCodes.Status403Forbidden,
            "svc.lobby.max_players" => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status409Conflict
        };
        return Results.Json(new { error = new { code = error.Code, message = error.Message } }, statusCode: status);
    }
}
