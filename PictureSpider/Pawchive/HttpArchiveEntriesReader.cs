using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace PictureSpider.Pawchive
{
    public class RemoteArchiveEntry
    {
        public string FullName { get; set; }
        public long CompressedLength { get; set; }
        public long Length { get; set; }
        public bool IsDirectory { get; set; }
        public bool IsEncrypted { get; set; }
    }

    public class HttpArchiveEntriesReader : IDisposable
    {
        private const int RequestTimeoutSeconds = 35;

        // ZIP EOCD 由 22 字节固定字段和最长 65535 字节注释组成。
        private const int EocdFixedLength = 22;
        private const int MaxZipCommentLength = UInt16.MaxValue;
        private const int MaxEocdLength = EocdFixedLength + MaxZipCommentLength;
        // 限制只用于解析 key.zip 的目录元数据，避免异常目录消耗过多内存。
        private const int MaxCentralDirectoryLength = 256 * 1024;
        private const int MaxEntryCount = 4096;
        private const uint EocdSignature = 0x06054b50;
        private const uint CentralDirectoryHeaderSignature = 0x02014b50;
        private const int EocdEntryCountOffset = 10;
        private const int EocdCentralDirectoryLengthOffset = 12;
        private const int EocdCentralDirectoryPositionOffset = 16;
        private const int EocdCommentLengthOffset = 20;
        private const int HeaderFlagsOffset = 8;

        private readonly HttpClient httpClient;
        private readonly string allowedHost;

        public HttpArchiveEntriesReader(string proxy, string _allowedHost, string userAgent)
        {
            allowedHost = _allowedHost;
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
                Proxy = String.IsNullOrEmpty(proxy) ? null : new WebProxy(proxy, false),
                UseProxy = !String.IsNullOrEmpty(proxy),
                UseCookies = false
            };
            httpClient = new HttpClient(handler);
            httpClient.Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds);
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        }

        public void Dispose()
        {
            httpClient.Dispose();
        }

        public async Task<(bool success, List<RemoteArchiveEntry> entries)> GetEntries(string url, string extension = ".zip",
            CancellationToken cancellationToken = default)
        {
            try
            {
                extension = extension.ToLowerInvariant();
                if (extension is not (".zip" or ".rar" or ".7z"))
                {
                    Console.Error.WriteLine($"[HttpArchiveEntriesReader] Unsupported archive extension: {extension}");
                    return (false, null);
                }
                return (true, await ReadEntries(url, extension, cancellationToken));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or OperationCanceledException
                or ArgumentException or NotSupportedException or SharpCompressException or OverflowException)
            {
                Console.Error.WriteLine($"[HttpArchiveEntriesReader] Failed to read {url}: {e.Message}");
                return (false, null);
            }
        }

        private async Task<List<RemoteArchiveEntry>> ReadEntries(string url, string extension, CancellationToken cancellationToken)
        {
            var uri = new Uri(url);
            long contentLength;
            EntityTagHeaderValue etag;
            DateTimeOffset? lastModified;
            using (var request = new HttpRequestMessage(HttpMethod.Head, uri))
            {
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException($"Remote archive HEAD failed: {(int)response.StatusCode}", null, response.StatusCode);
                ValidateUri(response.RequestMessage.RequestUri);
                uri = response.RequestMessage.RequestUri;
                if (!response.Headers.AcceptRanges.Contains("bytes"))
                    throw new IOException("Remote archive does not advertise byte range support.");
                contentLength = response.Content.Headers.ContentLength ?? -1;
                if (contentLength <= EocdFixedLength)
                    throw new InvalidDataException("Remote archive is too small.");
                etag = response.Headers.ETag;
                lastModified = response.Content.Headers.LastModified;
            }

            async Task<byte[]> ReadRemoteRange(long from, long to, CancellationToken token)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (etag is not null && !etag.IsWeak)
                    request.Headers.IfRange = new RangeConditionHeaderValue(etag);
                else if (lastModified.HasValue)
                    request.Headers.IfRange = new RangeConditionHeaderValue(lastModified.Value);
                return await ReadRange(httpClient, request, from, to, contentLength, token,
                    response => ValidateUri(response.RequestMessage.RequestUri));
            }
            // SharpCompress 列目录使用同步的可定位流，放到线程池避免阻塞调用线程。
            return await Task.Run(() => ReadArchiveEntries(contentLength, extension, ReadRemoteRange, cancellationToken), cancellationToken);
        }

        internal async Task<(bool success, bool imagesOnly)> CheckMegaImageArchive(CG.Web.MegaApiClient.INode node, Uri link)
        {
            var length = node.Size;
            if (length <= 0 || length > ArchiveExtractor.MaxArchiveBytes)
                return (true, false);
            var extension = Path.GetExtension(node.Name).ToLowerInvariant();
            try
            {
                // 分享密钥只在本地使用。MEGA 的 g 命令只需公开文件 ID。
                var command = new { a = "g", g = 1, p = node.Id, ssl = 2 };
                using var timeout = new CancellationTokenSource(httpClient.Timeout);
                var token = timeout.Token;
                using var reply = await httpClient.PostAsJsonAsync("https://g.api.mega.co.nz/cs", new[] { command }, token);
                reply.EnsureSuccessStatusCode();
                var metadata = (JToken.Parse(await reply.Content.ReadAsStringAsync(token)) as JArray)?.First as JObject;
                if (metadata?["g"] is not JValue { Value: string url } || !Uri.TryCreate(url, UriKind.Absolute, out var downloadUri)
                    || downloadUri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException("MEGA did not return a download URL.");

                var shareKey = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(link.Fragment.TrimStart('#'));
                if (shareKey.Length != 32)
                    throw new InvalidDataException("Invalid MEGA file key.");
                using var aes = Aes.Create();
                var fileKey = shareKey[..16];
                for (int i = 0; i < fileKey.Length; i++)
                    fileKey[i] ^= shareKey[16 + i];
                aes.Key = fileKey;

                async Task<byte[]> ReadMegaRange(long from, long to, CancellationToken cancellation)
                {
                    // MEGA 的分段 URL 返回所请求的密文。按原文件中的块号生成 CTR 密钥流。
                    var rangeUri = new UriBuilder(downloadUri) { Path = downloadUri.AbsolutePath + $"/{from}-{to}" }.Uri;
                    using var range = await httpClient.GetAsync(rangeUri, HttpCompletionOption.ResponseHeadersRead, cancellation);
                    range.EnsureSuccessStatusCode();
                    var count = checked((int)(to - from + 1));
                    if (range.Content.Headers.ContentLength is long returned && returned != count)
                        throw new InvalidDataException("Unexpected MEGA range length.");
                    var bytes = new byte[count];
                    using var stream = await range.Content.ReadAsStreamAsync(cancellation);
                    await stream.ReadExactlyAsync(bytes, cancellation);
                    if (range.Content.Headers.ContentLength == null && await stream.ReadAsync(new byte[1], cancellation) != 0)
                        throw new InvalidDataException("MEGA returned more than the requested byte range.");
                    int skip = (int)(from % 16);
                    var counters = new byte[((skip + count + 15) / 16) * 16];
                    long block = from / 16;
                    for (int i = 0; i < counters.Length; i += 16)
                    {
                        Array.Copy(shareKey, 16, counters, i, 8);
                        BinaryPrimitives.WriteInt64BigEndian(counters.AsSpan(i + 8), block++);
                    }
                    var mask = aes.EncryptEcb(counters, PaddingMode.None);
                    for (int i = 0; i < bytes.Length; i++)
                        bytes[i] ^= mask[skip + i];
                    return bytes;
                }

                var entries = await Task.Run(() => ReadArchiveEntries(length, extension, ReadMegaRange, token), token);
                return (true, PostDownloadPolicy.IsImageOnlyArchive(entries));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or OperationCanceledException
                or Newtonsoft.Json.JsonException or FormatException or ArgumentException or NotSupportedException or SharpCompressException
                or System.Security.Cryptography.CryptographicException or OverflowException)
            {
                Console.Error.WriteLine($"[Paw] MEGA archive inspection failed for {node.Id}: {e.Message}");
                return (false, false);
            }
        }

        internal static List<RemoteArchiveEntry> ReadArchiveEntries(long contentLength, string extension,
            Func<long, long, CancellationToken, Task<byte[]>> readRange, CancellationToken cancellationToken = default)
        {
            using var stream = new HttpRangeStream(contentLength, readRange, cancellationToken);
            int? expectedEntries = null;
            long directoryEnd = 0;
            long lastEntryEnd = 0;
            if (extension == ".zip")
            {
                if (contentLength <= EocdFixedLength)
                    throw new InvalidDataException("Remote ZIP is too small.");
                var tail = stream.CacheTail((int)Math.Min(MaxEocdLength, contentLength - 1));
                var offset = FindEocd(tail);
                if (offset < 0)
                    throw new InvalidDataException("ZIP end of central directory was not found.");
                // 包注释不参与预检，避免库将注释里的字节误作目录标记或文件名文本。
                tail.AsSpan(offset + EocdFixedLength).Clear();
                var count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(offset + EocdEntryCountOffset));
                var size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(offset + EocdCentralDirectoryLengthOffset));
                var start = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(offset + EocdCentralDirectoryPositionOffset));
                // 普通 ZIP 的目录可能跨过包尾缓存边界，一次补齐缺少的部分。ZIP64 由库定位。
                if (count != ushort.MaxValue && size != uint.MaxValue && start != uint.MaxValue)
                {
                    if (count > MaxEntryCount || size > MaxCentralDirectoryLength)
                        throw new InvalidDataException("Remote ZIP directory exceeds the configured metadata limits.");
                    expectedEntries = count;
                    directoryEnd = (long)start + size;
                    lastEntryEnd = start;
                    long tailStart = contentLength - tail.Length;
                    if (directoryEnd > tailStart + offset)
                        throw new InvalidDataException("Remote ZIP directory points outside the archive.");
                    if (size > 0 && start < tailStart)
                        stream.CacheRange(start, (int)(Math.Min(directoryEnd, tailStart) - start));
                }
            }
            var options = new ReaderOptions
            {
                ArchiveEncoding = new ArchiveEncoding
                {
                    Default = CodePagesEncodingProvider.Instance.GetEncoding("GB18030",
                        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                }
            };
            if (extension == ".zip")
                options.ArchiveEncoding.UTF8 = new UTF8Encoding(false, true);
            using IArchive archive = extension switch
            {
                ".zip" => ZipArchive.OpenArchive(stream, options),
                ".rar" => RarArchive.OpenArchive(stream, options),
                ".7z" => SevenZipArchive.OpenArchive(stream, options),
                _ => throw new NotSupportedException("Unsupported remote archive format.")
            };
            var result = new List<RemoteArchiveEntry>();
            Span<byte> header = stackalloc byte[HeaderFlagsOffset + sizeof(ushort)];
            try
            {
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Count >= MaxEntryCount)
                        throw new InvalidDataException("Remote archive contains too many entries.");
                    if (!entry.IsComplete || entry.IsSplitAfter || !String.IsNullOrEmpty(entry.LinkTarget))
                        throw new InvalidDataException("Split or linked archive entries are not supported.");
                    if (expectedEntries.HasValue && stream.Position > directoryEnd)
                        throw new InvalidDataException("Invalid ZIP central directory entry.");
                    bool encrypted = entry.IsEncrypted;
                    if (expectedEntries.HasValue)
                    {
                        // SharpCompress 只认常规加密位；普通 ZIP 仍按原规则排除仅标记强加密的条目。
                        long entryEnd = stream.Position;
                        stream.Position = lastEntryEnd;
                        stream.ReadExactly(header);
                        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != CentralDirectoryHeaderSignature)
                            throw new InvalidDataException("Invalid ZIP central directory entry.");
                        encrypted |= (header[HeaderFlagsOffset] & 0x41) != 0;
                        stream.Position = entryEnd;
                        lastEntryEnd = entryEnd;
                    }
                    result.Add(new RemoteArchiveEntry
                    {
                        FullName = entry.Key,
                        CompressedLength = entry.CompressedSize,
                        Length = entry.Size,
                        IsDirectory = entry.IsDirectory || (extension == ".zip" && entry.Key?.EndsWith('\\') == true),
                        IsEncrypted = encrypted
                    });
                }
            }
            catch (IndexOutOfRangeException e) when (extension == ".zip")
            {
                throw new InvalidDataException("Invalid ZIP central directory entry.", e);
            }
            if (expectedEntries.HasValue && (expectedEntries.Value != result.Count || lastEntryEnd != directoryEnd))
                throw new InvalidDataException("Unexpected data after the ZIP central directory.");
            if (result.Count > 0 && archive is IRarArchive rar && rar.IsMultipartVolume())
                throw new InvalidDataException("Multi-volume RAR archives are not supported.");
            return result;
        }

        internal static async Task<byte[]> ReadRange(HttpClient client, HttpRequestMessage request,
            long from, long to, long totalLength, CancellationToken cancellationToken,
            Action<HttpResponseMessage> validateResponse)
        {
            var expectedLength = checked(to - from + 1);
            if (expectedLength <= 0 || expectedLength > MaxCentralDirectoryLength)
                throw new InvalidDataException("Invalid remote archive byte range.");
            request.Headers.Range = new RangeHeaderValue(from, to);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Remote archive HTTP {(int)response.StatusCode}", null, response.StatusCode);
                throw new IOException($"Remote archive ignored the byte range request: {(int)response.StatusCode}");
            }
            validateResponse(response);
            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange is null || contentRange.From != from || contentRange.To != to || contentRange.Length != totalLength)
                throw new InvalidDataException("Remote archive returned an unexpected content range.");
            if (response.Content.Headers.ContentEncoding.Count > 0)
                throw new InvalidDataException("Encoded byte range responses are not supported.");
            if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value != expectedLength)
                throw new InvalidDataException("Remote archive returned an unexpected range length.");

            var result = new byte[expectedLength];
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await stream.ReadExactlyAsync(result, cancellationToken);
            var extra = new byte[1];
            if (await stream.ReadAsync(extra.AsMemory(0, 1), cancellationToken) != 0)
                throw new InvalidDataException("Remote archive range exceeded the requested length.");
            return result;
        }

        private void ValidateUri(Uri uri)
        {
            if (uri is null || uri.Scheme != Uri.UriSchemeHttps
                || !(uri.Host.Equals(allowedHost, StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith("." + allowedHost, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Unexpected remote archive host.");
        }

        private static int FindEocd(byte[] data)
        {
            for (var offset = data.Length - EocdFixedLength; offset >= 0; --offset)
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) == EocdSignature)
                {
                    var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + EocdCommentLengthOffset));
                    if (offset + EocdFixedLength + commentLength == data.Length)
                        return offset;
                }
            return -1;
        }
    }
}
