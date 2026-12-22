using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Pulse.Core.Ingest;
using Pulse.Core.IO;

namespace Pulse.Api.Ingest;

/// <summary>
/// Reads the JSON body of a request an API key made: media type and encoding,
/// size before and after decompression, then the contract's strict parsing.
/// </summary>
internal static class IngestBody
{
    /// <summary>The parsed body, or the problem to answer with. A body of <c>null</c> parses to <see langword="null"/> without a problem.</summary>
    public static async Task<(T? Value, IResult? Problem)> ReadAsync<T>(HttpContext http, int maxBytes, CancellationToken cancellationToken)
        where T : class
    {
        IResult TooLarge() => IngestProblems.Result(http, IngestProblems.PayloadTooLarge(maxBytes));

        if (!http.Request.HasJsonContentType())
        {
            return (null, IngestProblems.Result(http, IngestProblems.UnsupportedMediaType("Send 'Content-Type: application/json'.")));
        }

        if (!TryGetEncoding(http.Request, out var gzip))
        {
            return (null, IngestProblems.Result(http, IngestProblems.UnsupportedMediaType("Supported 'Content-Encoding' values: gzip, identity.")));
        }

        if (http.Request.ContentLength > maxBytes)
        {
            return (null, TooLarge());
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = maxBytes;
        }

        try
        {
            Stream body = new LimitedReadStream(http.Request.Body, maxBytes, ownsInner: false);
            if (gzip)
            {
                body = new LimitedReadStream(new GZipStream(body, CompressionMode.Decompress), maxBytes, ownsInner: true);
            }

            await using (body)
            {
                return (await JsonSerializer.DeserializeAsync<T>(body, IngestJson.Request, cancellationToken), null);
            }
        }
        catch (PayloadTooLargeException)
        {
            return (null, TooLarge());
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, TooLarge());
        }
        catch (InvalidDataException)
        {
            return (null, IngestProblems.Result(http, IngestProblems.InvalidGzip()));
        }
        catch (JsonException exception)
        {
            return (null, IngestProblems.Result(http, IngestProblems.InvalidJson(exception.Path)));
        }
    }

    internal static bool TryGetEncoding(HttpRequest request, out bool gzip)
    {
        gzip = false;
        var encodings = request.Headers.ContentEncoding;
        if (encodings.Count == 0)
        {
            return true;
        }

        if (encodings.Count > 1)
        {
            return false;
        }

        var encoding = encodings[0]?.Trim();
        if (string.Equals(encoding, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            gzip = true;
            return true;
        }

        return string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase);
    }
}
