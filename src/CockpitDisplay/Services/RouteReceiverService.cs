using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CockpitDisplay.Models;

namespace CockpitDisplay.Services;

/// <summary>
/// Receives the active flight plan pushed over HTTP by an EFB (VFRTrack).
///
///   POST    http://&lt;pi&gt;:49010/api/route  — "vfrtrack-route" v1 JSON
///   OPTIONS http://&lt;pi&gt;:49010/api/route  — CORS preflight
///
/// The route is only held in memory; an empty waypoints array clears it.
/// </summary>
public class RouteReceiverService : IDisposable
{
    private const int    Port            = 49010;
    private const string Path            = "/api/route";
    private const int    MaxBodyBytes    = 256 * 1024;
    private const string Protocol        = "vfrtrack-route";
    private const int    ProtocolVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // ── Event pushed to UI (null = route cleared) ──────────
    public event Action<RouteData?>? RouteChanged;

    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _ct;
    private readonly HttpListener _listener = new();

    // ── Bind host ("*" in production; "localhost" for dev on Windows,
    //    where a wildcard prefix needs admin rights) ─────────
    private readonly string _host;

    public RouteReceiverService(string host = "*")
    {
        _host = host;
        _ct   = _cts.Token;
    }

    public void Start()
    {
        _ = Task.Run(ListenLoop);
    }

    // ── Accept loop ───────────────────────────────────────
    private async Task ListenLoop()
    {
        if (_ct.IsCancellationRequested) return;

        try
        {
            _listener.Prefixes.Add($"http://{_host}:{Port}{Path}/");
            _listener.Start();
            Console.WriteLine($"[Route] listening on port {Port}, path {Path}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Route] receiver disabled, could not listen on port {Port}: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        while (!_ct.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                // Not awaited, so one stalled client can't block the next push
                _ = Task.Run(() => HandleRequest(context));
            }
            catch (Exception ex)
            {
                // Dispose() closes the listener, which lands here
                if (_ct.IsCancellationRequested) return;
                if (!_listener.IsListening)
                {
                    Console.WriteLine($"[Route] listener stopped: {ex.GetType().Name}: {ex.Message}");
                    return;
                }
                await Task.Delay(1000);
            }
        }
    }

    // ── Request handling ──────────────────────────────────
    private async Task HandleRequest(HttpListenerContext context)
    {
        var request  = context.Request;
        var response = context.Response;
        try
        {
            response.Headers["Access-Control-Allow-Origin"] = "*";

            // The listener prefix also matches sub-paths such as /api/route/foo
            if (request.Url?.AbsolutePath.TrimEnd('/') != Path)
            {
                response.StatusCode = 404;
                return;
            }

            switch (request.HttpMethod)
            {
                case "OPTIONS":
                    response.Headers["Access-Control-Allow-Methods"] = "POST, OPTIONS";
                    response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
                    response.StatusCode = 204;
                    return;

                case "POST":
                    break;

                default:
                    response.Headers["Allow"] = "POST, OPTIONS";
                    response.StatusCode = 405;
                    return;
            }

            var body = await ReadBody(request);
            if (body == null)
            {
                response.KeepAlive = false; // unread body still on the wire
                await WriteJson(response, 413, "{\"ok\":false}");
                return;
            }

            bool parsed = TryParse(body, out bool accepted, out var route);
            if (accepted) Publish(route);
            await WriteJson(response, parsed ? 200 : 400, parsed ? "{\"ok\":true}" : "{\"ok\":false}");
        }
        catch
        {
            // Client went away or sent something unreadable. Not logged: a
            // misbehaving client would mean constant journal writes (SD wear).
            try { response.StatusCode = 500; } catch { /* headers already sent */ }
        }
        finally
        {
            try { response.Close(); } catch { /* connection already gone */ }
        }
    }

    /// <summary>Reads the body, or returns null if it exceeds MaxBodyBytes.</summary>
    private static async Task<byte[]?> ReadBody(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaxBodyBytes) return null;

        // Count while reading too: chunked requests don't declare a length
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await request.InputStream.ReadAsync(buf)) > 0)
        {
            if (ms.Length + n > MaxBodyBytes) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static async Task WriteJson(HttpListenerResponse response, int status, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode      = status;
        response.ContentType     = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    // Last accepted route, for change detection. Requests run concurrently.
    private readonly Lock _lock = new();
    private RouteData? _lastRoute;

    private void Publish(RouteData? route)
    {
        lock (_lock)
        {
            // Only log changes: an EFB re-sending the same route every few
            // seconds would otherwise mean constant journal writes (SD wear).
            if (!IsSameRoute(_lastRoute, route))
            {
                Console.WriteLine(route == null
                    ? "[Route] cleared"
                    : $"[Route] received {route.Waypoints.Length} waypoints, directTo={route.IsDirectTo}, activeLeg={route.ActiveLegIndex}");
            }
            _lastRoute = route;

            // Always applied, so changes to unlogged fields (e.g. alternate) still show
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => RouteChanged?.Invoke(route));
        }
    }

    private static bool IsSameRoute(RouteData? a, RouteData? b)
    {
        if (a == null || b == null) return a == b;
        return a.ActiveLegIndex == b.ActiveLegIndex
            && a.IsDirectTo == b.IsDirectTo
            && a.DirectLegOrigin == b.DirectLegOrigin   // records compare by value
            && a.Waypoints.SequenceEqual(b.Waypoints);
    }

    // ── Parsing ───────────────────────────────────────────
    // Fields are JsonElement so one oddly-typed value costs only that field
    // or waypoint, not the whole payload.
    private sealed class RouteMessage
    {
        public JsonElement Protocol { get; set; }
        public JsonElement Version { get; set; }
        public JsonElement UpdatedAt { get; set; }
        public JsonElement IsDirectTo { get; set; }
        public JsonElement ActiveLegIndex { get; set; }
        public JsonElement CruiseAltitudeFt { get; set; }
        public JsonElement DirectLegOrigin { get; set; }
        public JsonElement Alternate { get; set; }
        public JsonElement Waypoints { get; set; }
    }

    private sealed class PointMessage
    {
        public JsonElement Ident { get; set; }
        public JsonElement Name { get; set; }
        public JsonElement Lat { get; set; }
        public JsonElement Lng { get; set; }
        public JsonElement Type { get; set; }
    }

    /// <summary>
    /// Returns false for bad JSON (→ 400). accepted is false for valid JSON
    /// that isn't our protocol/version. route is null when it clears the route.
    /// </summary>
    private static bool TryParse(byte[] body, out bool accepted, out RouteData? route)
    {
        accepted = false;
        route    = null;

        RouteMessage? m;
        try { m = JsonSerializer.Deserialize<RouteMessage>(body, JsonOptions); }
        catch (JsonException) { return false; }
        if (m == null) return false;

        if (Text(m.Protocol) != Protocol || Number(m.Version) != ProtocolVersion) return true;
        if (m.Waypoints.ValueKind != JsonValueKind.Array) return false;

        double rawLeg = Number(m.ActiveLegIndex) ?? 0;

        // Skipped waypoints shift the ones after them down, so recount the
        // active leg's start as the last kept waypoint at or before it.
        var waypoints = new List<RouteWaypoint>();
        int activeLeg = -1;
        int index = 0;
        foreach (var element in m.Waypoints.EnumerateArray())
        {
            var wp = ParsePoint(element);
            if (wp != null)
            {
                waypoints.Add(wp);
                if (index <= rawLeg) activeLeg++;
            }
            index++;
        }

        accepted = true;
        if (waypoints.Count == 0) return true;

        var origin = ParsePoint(m.DirectLegOrigin);
        route = new RouteData
        {
            UpdatedAt        = Text(m.UpdatedAt),
            IsDirectTo       = m.IsDirectTo.ValueKind == JsonValueKind.True,
            // Last valid leg starts at the second-to-last waypoint
            ActiveLegIndex   = Math.Clamp(activeLeg, 0, Math.Max(0, waypoints.Count - 2)),
            CruiseAltitudeFt = Number(m.CruiseAltitudeFt),
            DirectLegOrigin  = origin == null ? null : new RoutePoint(origin.Lat, origin.Lon),
            Alternate        = ParsePoint(m.Alternate),
            Waypoints        = waypoints.ToArray(),
        };
        return true;
    }

    private static RouteWaypoint? ParsePoint(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;

        var p = element.Deserialize<PointMessage>(JsonOptions);
        if (p == null
            || Number(p.Lat) is not (>= -90 and <= 90) || Number(p.Lng) is not (>= -180 and <= 180))
            return null;

        return new RouteWaypoint(
            Text(p.Ident).Trim(), Text(p.Name), Text(p.Type),
            p.Lat.GetDouble(), p.Lng.GetDouble());
    }

    private static string Text(JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";

    private static double? Number(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double d) ? d : null;

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Close(); } catch { /* never started */ }
        _cts.Dispose();
    }
}
