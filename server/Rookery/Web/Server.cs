using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;

namespace Rookery;

public record Reply(int Status, (string Name, string Value)[] Headers, byte[] Body)
{
    public static Reply Text(int status, string message) =>
        new(status, [("Content-Type", "text/plain; charset=utf-8")], Encoding.UTF8.GetBytes(message));

    public static Reply Json(int status, JsonNode? value) =>
        new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store")], Encoding.UTF8.GetBytes(Py.Dumps(value)));
}

/// <summary>Kestrel, and nothing more: POST / is the webhook, the rest is Web.Route().</summary>
public static class Server
{
    private const int MaxBody = 26 * 1024 * 1024;   // GitHub caps a webhook payload at 25 MB

    private static readonly (string, string)[] Always = [("X-Content-Type-Options", "nosniff"), ("X-Frame-Options", "DENY"), ("Referrer-Policy", "same-origin")];

    /// <summary>Starts to listen; host "" is every interface. An empty builder: no appsettings.json, no ASPNETCORE_* and no
    /// request log. Shutdown on SIGTERM and Ctrl+C is the host's own.</summary>
    public static WebApplication Listen(string host, int port)
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = MaxBody;
            o.Listen(host == "" ? IPAddress.Any : Dns.GetHostAddresses(host, AddressFamily.InterNetwork)[0], port);
        });
        var app = builder.Build();
        app.Run(Answer);
        app.Start();
        return app;
    }

    private static async Task Answer(HttpContext http)
    {
        var (request, url) = (http.Request, http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget);
        if (request.ContentLength > MaxBody)
        {
            await Send(http, Reply.Text(413, "too large"));
            return;
        }
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body);
        var raw = body.ToArray();
        if (request.Method != "POST" || url.Split('?')[0] != "/")
        {
            var (cookies, csrf) = (request.Headers.Cookie.ToString(), request.Headers["X-CSRF-Token"].ToString());
            // a thread of its own: a page that waits for git or GitHub must not starve the webhook's pool
            await Send(http, await Task.Factory.StartNew(() => Safe(request.Method == "HEAD" ? "GET" : request.Method, url, cookies, csrf, raw),
                TaskCreationOptions.LongRunning));
            return;
        }
        if (!Webhook.Signed(raw, request.Headers["X-Hub-Signature-256"].ToString()))
        {
            await Send(http, new(401, [], []));
            return;
        }
        var (name, delivery) = (request.Headers["X-GitHub-Event"].ToString(), request.Headers["X-GitHub-Delivery"].ToString());
        await Send(http, new(204, [], []));
        await http.Response.CompleteAsync();   // GitHub waits 10 s; what follows calls its API
        _ = Task.Run(() => Webhook.Take(name, delivery, raw));
    }

    private static Reply Safe(string method, string url, string cookies, string csrf, byte[] body)
    {
        try
        {
            return Web.Route(method, url, cookies, csrf, body);
        }
        catch (Exception e)
        {
            Shell.Log($"{method} {url.Split('?')[0]} failed: {e.Message}");   // never the query: a sign-in code is in it
            return Reply.Text(500, "internal error");
        }
    }

    private static async Task Send(HttpContext http, Reply reply)
    {
        http.Response.StatusCode = reply.Status;
        foreach (var (name, value) in Always.Concat(reply.Headers))
            http.Response.Headers.Append(name, value);
        if (reply.Status == 204)
            return;
        http.Response.ContentLength = reply.Body.Length;
        if (http.Request.Method != "HEAD")
            await http.Response.Body.WriteAsync(reply.Body);
    }
}
