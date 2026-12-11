using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace Glowcam.Server;

/// <summary>
/// The phone server, hosted inside Glowcam.exe:
///   https://0.0.0.0:HTTPS_PORT  – phone (camera.html needs a secure page)
///   http://127.0.0.1:HTTP_PORT  – this PC (viewer, OBS)
/// Serves wwwroot (= ../../public), /info.json, /qr.svg and the /ws signaling socket.
/// </summary>
public sealed class WebServer : IAsyncDisposable
{
    private readonly AppConfig _config;
    private WebApplication? _app;

    public SignalingHub Hub { get; }

    public WebServer(AppConfig config)
    {
        _config = config;
        Hub = new SignalingHub(config);
    }

    public async Task StartAsync()
    {
        var certificate = Certificates.LoadOrCreate();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            EnvironmentName = Environments.Production,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Any, _config.HttpsPort, listen => listen.UseHttps(certificate));
            kestrel.Listen(IPAddress.Loopback, _config.HttpPort);
        });

        var app = builder.Build();

        // Same headers as the Node server.
        app.Use(async (context, next) =>
        {
            var h = context.Response.Headers;
            h.CacheControl = "no-store";
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h["Permissions-Policy"] = "camera=(self), microphone=(self)";
            await next();
        });

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            KeepAliveTimeout = TimeSpan.FromSeconds(15), // drop phones that stop answering
        });
        app.Map("/ws", Hub.HandleAsync);

        app.MapGet("/info.json", () => Results.Json(new
        {
            phoneUrl = _config.PhoneUrl,
            lanUrls = Network.LanAddresses().Select(ip => $"https://{ip}:{_config.HttpsPort}/camera.html"),
            viewerUrl = _config.ViewerUrl,
            pinRequired = _config.Pin.Length > 0,
            desktop = true,
        }, JsonSerializerOptions.Web));

        app.MapGet("/qr.svg", () => Results.Text(QrSvg(_config.PhoneUrl), "image/svg+xml"));

        app.UseDefaultFiles();
        // MediaPipe (beauty filters) ships .mjs, .wasm and a .task model;
        // make sure all three are served with the right types.
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".mjs"] = "text/javascript";
        types.Mappings[".wasm"] = "application/wasm";
        types.Mappings[".task"] = "application/octet-stream";
        app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = types });

        await app.StartAsync();
        _app = app;
    }

    public static string QrSvg(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(8);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _app.StopAsync(timeout.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
        _app = null;
    }
}
