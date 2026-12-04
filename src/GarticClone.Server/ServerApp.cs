using System.Text.Json;
using GarticClone.Server.Modules;
using GarticClone.Server.Modules.Session;
using GarticClone.Server.Protocol;
using GarticClone.Server.Protocol.Opcodes;
using GarticClone.Server.Telemetry;
using GarticClone.Server.Transport;
using GarticClone.Server.Utils;

namespace GarticClone.Server;

public sealed class ServerApp
{
    private readonly Logger _log = Log.For("server");
    private readonly SessionModule? _sessionModule;
    private readonly string? _staticRoot;
    private Timer? _evictionTimer;
    private int _tickCount;

    public WebSocketServer WebSockets { get; }
    public ServerServices Services { get; }
    public Dispatcher Dispatcher { get; }
    public Heartbeat Heartbeat { get; }
    public int Port => WebSockets.Port;

    private ServerApp(ServerConfig config)
    {
        _staticRoot = config.StaticRoot is null ? null : Path.GetFullPath(config.StaticRoot);
        OpcodeRegistry.Validate();

        var sessions = new SessionRegistry();
        var bandwidth = new BandwidthMonitor(config.TelemetryWindowMs, config.TelemetryBucketMs);
        Heartbeat = new Heartbeat(
            config.HeartbeatInterval,
            config.HeartbeatMaxMissed,
            onRtt: bandwidth.RecordRtt,
            onDead: id => _log.Warn($"client {id} missed {config.HeartbeatMaxMissed} heartbeats, terminating"));

        Services = new ServerServices { Sessions = sessions, Bandwidth = bandwidth, Heartbeat = Heartbeat };
        Dispatcher = new Dispatcher(Services);

        var modules = ModuleList.Create();
        foreach (var module in modules) Dispatcher.RegisterModule(module);
        _sessionModule = modules.OfType<SessionModule>().FirstOrDefault();

        WebSockets = new WebSocketServer(config.Host, config.Port, config.WsPath, config.MaxMessageSize, config.AllowedOrigins)
        {
            HttpHandler = HandleHttp,
        };
        WebSockets.Rejected += (status, reason, remote) => _log.Warn($"upgrade rejected {status} {reason} from {remote}");
        WebSockets.ConnectionOpened += (conn, _) => OnConnection(conn);
    }

    public static ServerApp Start(ServerConfig config)
    {
        var app = new ServerApp(config);
        app.WebSockets.Start();
        app.Heartbeat.Start();

        //Her 5 saniyede bir 30 sn'lik bekleme süresini aşan kopuk oyuncuları kontrol eder
        app._evictionTimer = new Timer(_ =>
        {
            try
            {
                app._sessionModule?.TickDeadlines(app.Services.Sessions);
                if (Interlocked.Increment(ref app._tickCount) % 5 == 0)
                    app._sessionModule?.EvictExpired(app.Services.Sessions);
            }
            catch (Exception ex)
            {
                app._log.Error("room tick timer failed", ex);
            }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        app._log.Info($"listening on ws://{config.Host}:{app.Port}{config.WsPath}");
        return app;
    }

    private void OnConnection(WebSocketConnection conn)
    {
        var session = new ClientSession(conn, Services.Bandwidth);
        Services.Sessions.Add(session);
        Services.Bandwidth.Attach(session.Id, conn);
        _log.Info($"connected {session.Id} ({conn.RemoteAddress})");

        conn.MessageReceived += (c, msg) =>
        {
            if (!msg.IsBinary)
            {
                c.Close(CloseCode.UnsupportedData, "binary messages only");
                return;
            }
            Dispatcher.Dispatch(session, msg.Data);
        };

        conn.Closed += (code, reason) =>
        {
            _sessionModule?.OnClientDisconnected(session.Id, Services.Sessions);
            Services.Sessions.Remove(session.Id);
            Services.Bandwidth.Detach(session.Id);
            _log.Info($"disconnected {session.Id} code={code}{(reason.Length > 0 ? $" reason=\"{reason}\"" : "")}");
        };

        Heartbeat.Track(session.Id, conn);
    }

    private HttpResponse? HandleHttp(HttpRequest req) => req.Path switch
    {
        "/health" => Json(new { ok = true, clients = Services.Sessions.Count }),
        "/telemetry" => Json(Services.Bandwidth.SnapshotAll(), indented: true),
        _ => ServeStatic(req.Path),
    };

    private HttpResponse? ServeStatic(string requestPath)
    {
        if (_staticRoot is null) return null;

        string decodedPath = Uri.UnescapeDataString(requestPath);
        if (decodedPath.Contains('\0'))
            return new HttpResponse(400, "text/plain", "Bad Request");

        string relativePath = (decodedPath == "/" ? "index.html" : decodedPath.TrimStart('/'))
            .Replace('/', Path.DirectorySeparatorChar);
        string filePath = Path.GetFullPath(Path.Combine(_staticRoot, relativePath));
        string rootPrefix = _staticRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _staticRoot
            : _staticRoot + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!filePath.StartsWith(rootPrefix, comparison) || !File.Exists(filePath))
            return null;

        string contentType = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".css" => "text/css",
            ".html" => "text/html",
            ".ico" => "image/x-icon",
            ".jpeg" or ".jpg" => "image/jpeg",
            ".js" => "text/javascript",
            ".json" => "application/json",
            ".png" => "image/png",
            ".svg" => "image/svg+xml",
            ".wasm" => "application/wasm",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream",
        };
        return new HttpResponse(200, contentType, File.ReadAllBytes(filePath));
    }

    private static HttpResponse Json(object value, bool indented = false) =>
        new(200, "application/json",
            JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonPayload.Options) { WriteIndented = indented }));

    public async Task StopAsync()
    {
        _evictionTimer?.Dispose();
        Heartbeat.Stop();
        await WebSockets.StopAsync();
        _log.Info("stopped");
    }
}