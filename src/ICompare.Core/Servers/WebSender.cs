using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace ICompare.Core.Servers;

/// <summary>Sends requests to a web server and waits for the answers. Can be used by many threads at the same time.</summary>
internal sealed partial class WebSender : IDisposable
{
    /// <summary>How long to wait if nothing arrives and nothing can be sent.</summary>
    public static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(100);

    /// <summary>Some servers put a large file together or look for viruses in it before they answer.</summary>
    private static readonly TimeSpan MaxThinking = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    /// <summary>After a failure, how long to wait before the next try. Otherwise each of thousands of files would wait for the server.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    private const int MaxTries = 4;

    private readonly ServerAddress _address;
    private readonly CertificateCheck _certificates;
    private readonly ICredentials? _credentials;

    /// <summary>All that were used, because others can still be busy with an old one.</summary>
    private readonly ConcurrentBag<HttpClient> _clients = [];
    private volatile HttpClient _client;

    /// <summary>
    /// For the last try. It opens a connection for every request. A few servers hang up after each answer without telling
    /// so before, and with many threads another one can always be the first to get a new connection.
    /// </summary>
    private readonly Lazy<HttpClient> _lastClient;
    private readonly string _root;
    private volatile Tuple<long, string>? _failure;

    /// <param name="credentials">For servers that do not want to have the password itself. Null if the requests bring everything along.</param>
    public WebSender(ServerAddress address, CertificateCheck certificates, ICredentials? credentials = null)
    {
        (_address, _certificates, _credentials) = (address, certificates, credentials);
        string host = address.Host.Contains(':') ? $"[{address.Host}]" : address.Host;
        _root = string.Create(CultureInfo.InvariantCulture, $"{(address.Protocol.IsEncrypted() ? "https" : "http")}://{host}:{address.Port}");
        _client = CreateClient();
        _lastClient = new Lazy<HttpClient>(() => CreateClient(keepsConnections: false));
    }

    /// <summary>True if errors of the server are nothing unusual, and gone the next time.</summary>
    public bool RepeatsErrors { get; init; }

    public void Dispose()
    {
        foreach (var client in _clients) client.Dispose();
    }

    private HttpClient CreateClient(bool keepsConnections = true)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = ConnectTimeout,
            Credentials = _credentials,
            PreAuthenticate = _credentials is not null,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(50), // Many servers give up after a minute.
            PooledConnectionLifetime = keepsConnections ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
            UseProxy = !IsThisComputer(_address.Host),
            SslOptions = new SslClientAuthenticationOptions { TargetHost = _address.Host, RemoteCertificateValidationCallback = _certificates.Accept },
        }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ICompare", "1.0"));
        _clients.Add(client);
        return client;
    }

    /// <summary>The address of a file or folder on the web.</summary>
    /// <param name="query">What follows after the question mark, already in the right form.</param>
    public Uri GetUri(string path, string query = "")
    {
        var text = new StringBuilder(_root);
        foreach (string name in path.Split('/').Skip(1)) text.Append('/').Append(Uri.EscapeDataString(name));
        if (query.Length > 0) text.Append('?').Append(query);
        return new Uri(text.ToString());
    }

    /// <summary>Sends a request and returns the answer, whatever it is.</summary>
    /// <param name="create">Creates the request. It is called again for another try.</param>
    /// <param name="repeats">Try again if the server is busy or the connection was lost. A change may have happened already then, see <see cref="WebAnswer.WasRepeated"/>.</param>
    /// <exception cref="IOException">There is no answer.</exception>
    public WebAnswer Send(Func<HttpRequestMessage> create, bool repeats, CancellationToken cancellationToken)
    {
        bool wasLost = false;
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_failure is { } failure && Stopwatch.GetElapsedTime(failure.Item1) < Pause) throw new IOException(failure.Item2);
            var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var client = attempt == MaxTries ? _lastClient.Value : _client;
            try
            {
                limit.CancelAfter(MaxSilence);
                using var request = create();
                if (request.Content is UploadContent upload) upload.Start(limit);
                var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).GetAwaiter().GetResult();
                _failure = null;
                var answer = new WebAnswer(_address.DisplayName, response, limit, cancellationToken) { WasRepeated = wasLost };
                if (!repeats || attempt == MaxTries || !IsBusy(response.StatusCode)) return answer;
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1 << (attempt - 1));
                if (delay > TimeSpan.FromSeconds(30)) return answer;
                answer.Dispose();
                cancellationToken.WaitHandle.WaitOne(delay);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or SourceException)
            {
                limit.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                if (e is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } && _certificates.AskUser()) continue;
                var error = Explain(e);
                if (e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
                {
                    _failure = Tuple.Create(Stopwatch.GetTimestamp(), error.Message);
                    throw error;
                }

                // If one connection is dead, all others that are open often are too, for example after this computer has slept.
                if (error is LostConnectionException && client == _client) _client = CreateClient();
                if (!repeats || attempt == MaxTries || e is OperationCanceledException || error is not LostConnectionException) throw error;
                wasLost = true;
                cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(0.5 * (attempt - 1))); // The first time, the server has often just closed an old connection.
            }
        }
    }

    /// <summary>Tells in plain words why there is no answer.</summary>
    private Exception Explain(Exception error)
    {
        string name = _address.DisplayName;
        for (var e = error; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SourceException source:
                    return source.InnerException!;
                case OperationCanceledException or TimeoutException:
                    return new IOException($"{name} does not answer.", error);
                case SocketException socket when error is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }:
                    return new IOException($"There is no connection to {name}. {socket.Message}", error);
                case AuthenticationException:
                    return new IOException($"{name} could not agree on a safe connection. {e.InnerException?.Message ?? e.Message}", error);
            }
        }

        return new LostConnectionException($"The connection to {name} was lost.", error);
    }

    private bool IsBusy(HttpStatusCode status) =>
        (status == HttpStatusCode.InternalServerError && RepeatsErrors) || status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static bool IsThisComputer(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>A file on its way to the server. It can start again from the beginning if the contents can.</summary>
    internal sealed class UploadContent(Stream contents, long length, Action<long>? written) : HttpContent
    {
        private const int BufferSize = 128 * 1024;

        private readonly long _start = contents.CanSeek ? contents.Position : 0;
        private CancellationTokenSource? _limit;
        private long _reported;

        /// <summary>From now on, every part that was sent gives the server more time.</summary>
        public void Start(CancellationTokenSource limit) => _limit = limit;

        protected override bool TryComputeLength(out long result)
        {
            result = length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, default);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[BufferSize];
            long left = length;
            if (contents.CanSeek) contents.Position = _start;
            while (true)
            {
                int count = Read(buffer);
                if (count > left || (count == 0 && left > 0)) throw new SourceException(new IOException("The file has changed while it was being copied."));
                if (count == 0) break;
                await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                left -= count;
                _limit?.CancelAfter(left == 0 ? MaxThinking : MaxSilence);

                // The second time is no news.
                long more = length - left - _reported;
                if (more <= 0) continue;
                _reported += more;
                written?.Invoke(more);
            }
        }

        /// <summary>Does nothing, because the request can be sent again. The contents belong to somebody else.</summary>
        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Then it could not be used again.")]
        protected override void Dispose(bool disposing)
        {
        }

        private int Read(byte[] buffer)
        {
            try
            {
                return contents.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            }
            catch (Exception e)
            {
                throw new SourceException(e);
            }
        }
    }

    /// <summary>Nobody knows if the server has done what it should.</summary>
    private sealed class LostConnectionException(string message, Exception inner) : IOException(message, inner);

    /// <summary>Something is wrong with the file, and not with the server.</summary>
    private sealed class SourceException(Exception inner) : Exception(inner.Message, inner);
}

/// <summary>What a web server answers. The contents are read only when somebody wants them.</summary>
internal sealed partial class WebAnswer(string server, HttpResponseMessage response, CancellationTokenSource limit, CancellationToken cancellationToken) : IDisposable
{
    private string? _text;

    public HttpStatusCode Status => response.StatusCode;

    /// <summary>True if the connection was lost before. The first request may have worked, so that the second one had nothing left to do.</summary>
    public bool WasRepeated { get; init; }

    public bool IsOk => response.IsSuccessStatusCode;

    public HttpResponseHeaders Headers => response.Headers;

    public HttpContentHeaders ContentHeaders => response.Content.Headers;

    /// <summary>The value of a header, or null if there is none.</summary>
    public string? Find(string header) =>
        response.Headers.TryGetValues(header, out var values) || response.Content.Headers.TryGetValues(header, out values) ? string.Join(", ", values) : null;

    public void Dispose()
    {
        response.Dispose();
        limit.Dispose();
    }

    /// <summary>Opens the contents. They belong to this answer, which is given back together with them.</summary>
    /// <param name="path">What is being read, for messages.</param>
    /// <param name="stopped">Called if somebody closes the contents before the end.</param>
    public Stream Open(string path, Action? stopped = null)
    {
        limit.CancelAfter(WebSender.MaxSilence);
        return new BodyStream(this, response.Content.ReadAsStream(cancellationToken), response.Content.Headers.ContentLength, path, stopped);
    }

    /// <summary>Reads all contents, which are not large.</summary>
    public MemoryStream Read(string path)
    {
        var contents = new MemoryStream();
        using (var stream = Open(path)) stream.CopyTo(contents);
        contents.Position = 0;
        return contents;
    }

    /// <summary>What the server says about a problem, or "" if it is nothing for people.</summary>
    public string ReadMessage() => Message().Match(ReadText()) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : "";

    /// <summary>The start of the contents as text. That is possible more than once.</summary>
    public string ReadText() => _text ??= ReadStart();

    private string ReadStart()
    {
        try
        {
            using var stream = Open("");
            byte[] buffer = new byte[64 * 1024];
            return Encoding.UTF8.GetString(buffer, 0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
        }
        catch (IOException)
        {
            return "";
        }
    }

    [GeneratedRegex(@"<(?:\w+:)?message[^>/]*>([^<]*)<", RegexOptions.IgnoreCase)]
    private static partial Regex Message();

    /// <summary>The contents while they arrive.</summary>
    private sealed class BodyStream(WebAnswer answer, Stream stream, long? length, string path, Action? stopped) : Stream
    {
        private readonly CancellationTokenSource _limit = answer.GetLimit();
        private long _position;
        private bool _isAtEnd;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        /// <summary>The length if the server has told it, or what is known to be there.</summary>
        public override long Length => Math.Max(length ?? 0, _position);

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            StopIfCancelled();
            try
            {
                _limit.CancelAfter(WebSender.MaxSilence);
                int read = stream.ReadAsync(buffer, offset, count, _limit.Token).GetAwaiter().GetResult();
                _limit.CancelAfter(Timeout.InfiniteTimeSpan); // The one who reads may take a break.
                _position += read;
                _isAtEnd = read == 0 || _position == length;
                return read;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or HttpRequestException)
            {
                StopIfCancelled();
                throw new IOException(answer.Explain(e, path), e);
            }
        }

        /// <summary>The server may keep the file locked as long as it is being read, so it should know soon that nobody wants it any more.</summary>
        private void StopIfCancelled()
        {
            if (!answer.IsCancelled) return;
            Dispose();
            answer.ThrowIfCancelled();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                answer.Dispose();
                if (!_isAtEnd) stopped?.Invoke();
                _isAtEnd = true;
            }

            base.Dispose(disposing);
        }
    }

    private CancellationTokenSource GetLimit() => limit;

    private bool IsCancelled => cancellationToken.IsCancellationRequested;

    private void ThrowIfCancelled() => cancellationToken.ThrowIfCancellationRequested();

    private string Explain(Exception error, string path) => error is OperationCanceledException ? $"{server} does not answer any more."
        : path.Length == 0 ? $"The connection to {server} was lost." : $"The connection to {server} was lost while '{path}' was being read.";
}
