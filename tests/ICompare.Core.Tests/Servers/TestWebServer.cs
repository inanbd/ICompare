using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using ICompare.Core.Servers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ICompare.Core.Tests.Servers;

/// <summary>A web server on this computer that runs as long as a test.</summary>
internal abstract class TestWebServer : IDisposable
{
    /// <summary>Not "localhost": Windows would try the IPv6 address first, and wait two seconds each time because nobody listens there.</summary>
    public const string Host = "127.0.0.1";

    private readonly WebApplication _application;

    protected TestWebServer(X509Certificate2? certificate, int port = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders().AddProvider(Log).SetMinimumLevel(LogLevel.Debug);
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = null;
            options.Listen(IPAddress.Loopback, port, listen =>
            {
                if (certificate is not null) listen.UseHttps(certificate, https => https.HandshakeTimeout = TimeSpan.FromMinutes(1));
            });
        });
        IsEncrypted = certificate is not null;
        _application = builder.Build();
        _application.Run(Serve);
        Task.Run(() => _application.StartAsync()).GetAwaiter().GetResult(); // Not on the thread of a window, which would wait for itself.
        Port = new Uri(_application.Urls.Single()).Port;
    }

    public int Port { get; }

    protected bool IsEncrypted { get; }

    /// <summary>What the server itself says, for example why it has closed a connection.</summary>
    public TestLog Log { get; } = new();

    /// <summary>Gets every request first. Returns true if it has answered.</summary>
    public Func<HttpContext, bool>? Intercept { get; set; }

    /// <summary>Gets every request after everything was done, but before the answer is on its way.</summary>
    public Action<HttpContext>? Finished { get; set; }

    /// <summary>All requests that arrived, like "GET /a b?c=d".</summary>
    public List<string> Requests { get; } = [];

    public abstract ServerAddress Address { get; }

    public void Dispose()
    {
        Task.Run(async () =>
        {
            await _application.StopAsync(new CancellationToken(true));
            await ((IAsyncDisposable)_application).DisposeAsync();
        }).GetAwaiter().GetResult();
        ServerPool.Disconnect(Address);
        ServerPool.Disconnect(Address with { User = "" });
    }

    /// <summary>Answers with a text. It can be read again after the request.</summary>
    public static bool Reply(HttpContext context, int status, string text = "", string type = "application/xml; charset=utf-8")
    {
        context.Response.StatusCode = status;
        if (text.Length == 0) return true;
        context.Response.ContentType = type;
        context.Response.WriteAsync(text).GetAwaiter().GetResult();
        return true;
    }

    protected static byte[] ReadBody(HttpContext context)
    {
        var body = new MemoryStream();
        context.Request.Body.CopyToAsync(body).GetAwaiter().GetResult();
        return body.ToArray();
    }

    protected abstract void Answer(HttpContext context, string path);

    /// <summary>Keeps the last lines, with the time and how busy this computer was.</summary>
    public sealed class TestLog : ILoggerProvider, ILogger
    {
        private readonly Queue<string> _lines = [];

        public override string ToString()
        {
            lock (_lines) return string.Join('\n', _lines);
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string line = $"{DateTime.UtcNow:mm:ss.fff} {formatter(state, exception)}{(exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})")}"
                + $" [{ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} waiting]";
            lock (_lines)
            {
                _lines.Enqueue(line);
                if (_lines.Count > 150) _lines.Dequeue();
            }
        }

        public void Dispose()
        {
        }
    }

    private Task Serve(HttpContext context) => Task.Run(() =>
    {
        if (Finished is not null) context.Response.OnStarting(() =>
        {
            Finished?.Invoke(context);
            return Task.CompletedTask;
        });
        context.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
        string path = context.Request.Path.Value!;
        lock (Requests) Requests.Add($"{context.Request.Method} {path}{WebUtility.UrlDecode(context.Request.QueryString.Value)}");
        if (Intercept?.Invoke(context) != true) Answer(context, path);
    });
}
