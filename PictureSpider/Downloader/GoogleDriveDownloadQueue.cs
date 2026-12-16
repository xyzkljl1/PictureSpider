using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Web;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PictureSpider.Pawchive;

namespace PictureSpider
{
    public class GoogleDriveResourceUnavailableException : HttpRequestException
    {
        public GoogleDriveResourceUnavailableException(HttpStatusCode statusCode, string responseContent)
            : base($"Google Drive HTTP {(int)statusCode}: {responseContent}", null, statusCode)
        {
        }
    }

    public class GoogleDriveDownloadQueue:BaseDownloadQueue, IDisposable
    {
        private HttpClient httpClient;
        private List<Task> downloading = new List<Task>();
        private SemaphoreSlim downloadLock;
        private readonly Stopwatch lastPreflightRequest = new();

        public GoogleDriveDownloadQueue(string proxy, string apiKey, int threads = 1)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads);
            downloadLock = new SemaphoreSlim(threads, threads);
            httpClient = new HttpClient(new HttpClientHandler
            {
                Proxy = new WebProxy(proxy, false)
            });
            httpClient.DefaultRequestHeaders.Add("X-Goog-Api-Key", apiKey);
        }

        public override Task<DownloadAddResult> Add(string url, string dir, string file_name)
            => Add(url, dir, file_name, null);

        public Task<DownloadAddResult> Add(string url, string dir, string file_name, Func<List<RemoteArchiveEntry>, bool> zipFilter)
        {
            try
            {
                var (fileId, resourceKey) = ParseLink(url);
                ArgumentException.ThrowIfNullOrWhiteSpace(file_name);
                var path = Path.GetFullPath(Path.Combine(dir, file_name));
                lock (downloading)
                    downloading.Add(DownloadTask(fileId, path, resourceKey, zipFilter));
                return Task.FromResult(DownloadAddResult.Added);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[GoogleDrive] Fail to queue: {e.Message}");
                return Task.FromResult(DownloadAddResult.Failed);
            }
        }

        private static (string fileId, string resourceKey) ParseLink(string url)
        {
            string fileId = url;
            string resourceKey = null;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != "drive.google.com")
                    throw new ArgumentException("Unsupported Google Drive URL.");
                var query = HttpUtility.ParseQueryString(uri.Query);
                resourceKey = query["resourcekey"];
                var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && parts[0] == "file" && parts[1] == "d")
                    fileId = parts[2];
                else if (uri.AbsolutePath == "/open" || uri.AbsolutePath == "/uc")
                    fileId = query["id"];
                else
                {
                    var folder = Regex.Match(uri.AbsolutePath, @"\A/drive/(?:u/\d+/)?folders/([A-Za-z0-9_-]+)/?\z");
                    if (!folder.Success)
                        throw new ArgumentException("Unsupported Google Drive URL.");
                    fileId = folder.Groups[1].Value;
                }
            }
            if (string.IsNullOrWhiteSpace(fileId) || !Regex.IsMatch(fileId, @"\A[A-Za-z0-9_-]+\z"))
                throw new ArgumentException("Invalid Google Drive file ID.");
            return (fileId, resourceKey);
        }

        public async Task<(string id, string name)> GetFileInfoAsync(string url)
        {
            var (fileId, resourceKey) = ParseLink(url);
            var file = await RequestMetadataAsync(
                $"/{Uri.EscapeDataString(fileId)}?fields=id,name&supportsAllDrives=true", fileId, resourceKey).ConfigureAwait(false);
            var name = file.Value<string>("name");
            if (string.IsNullOrWhiteSpace(name) || file.Value<string>("id") != fileId)
                throw new IOException("Invalid Google Drive file metadata.");
            return (fileId, name);
        }

        public async Task<List<(string id, string name, string url, long? size)>> GetFilesAsync(string url)
        {
            var (fileId, resourceKey) = ParseLink(url);
            var root = await RequestMetadataAsync(
                $"/{Uri.EscapeDataString(fileId)}?fields=id,name,mimeType,resourceKey,size&supportsAllDrives=true",
                fileId, resourceKey).ConfigureAwait(false);
            if (root.Value<string>("id") != fileId)
                throw new IOException("Invalid Google Drive file metadata.");
            root["resourceKey"] = root.Value<string>("resourceKey") ?? resourceKey;
            var pending = new Queue<JObject>();
            pending.Enqueue(root);
            var visited = new HashSet<string>();
            var files = new List<(string id, string name, string url, long? size)>();
            while (pending.Count > 0)
            {
                var file = pending.Dequeue();
                var id = file.Value<string>("id");
                var name = file.Value<string>("name");
                var mimeType = file.Value<string>("mimeType");
                var key = file.Value<string>("resourceKey");
                if (string.IsNullOrWhiteSpace(id) || !Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\z") ||
                    string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(mimeType))
                    throw new IOException("Invalid Google Drive file metadata.");
                if (!visited.Add(id))
                    continue;
                if (mimeType != "application/vnd.google-apps.folder")
                {
                    var fileUrl = $"https://drive.google.com/file/d/{id}/view";
                    if (!string.IsNullOrWhiteSpace(key))
                        fileUrl += "?resourcekey=" + Uri.EscapeDataString(key);
                    files.Add((id, name, fileUrl, file.Value<long?>("size")));
                    continue;
                }

                string pageToken = null;
                do
                {
                    var query = Uri.EscapeDataString($"'{id}' in parents and trashed = false");
                    var path = $"?q={query}&fields=nextPageToken,incompleteSearch,files(id,name,mimeType,resourceKey,size)" +
                        "&pageSize=1000&orderBy=name_natural&supportsAllDrives=true&includeItemsFromAllDrives=true";
                    if (!string.IsNullOrWhiteSpace(pageToken))
                        path += "&pageToken=" + Uri.EscapeDataString(pageToken);
                    var page = await RequestMetadataAsync(path, id, key).ConfigureAwait(false);
                    if (page.Value<bool?>("incompleteSearch") == true || page["files"] is not JArray children)
                        throw new IOException("Incomplete Google Drive folder listing.");
                    foreach (var child in children)
                    {
                        if (child is not JObject metadata)
                            throw new IOException("Invalid Google Drive file metadata.");
                        pending.Enqueue(metadata);
                    }
                    pageToken = page.Value<string>("nextPageToken");
                } while (!string.IsNullOrWhiteSpace(pageToken));
            }
            return files;
        }

        private async Task<T> RunPreflightRequest<T>(Func<Task<T>> startRequest)
        {
            var remaining = TimeSpan.FromSeconds(Random.Shared.Next(150, 211)) - lastPreflightRequest.Elapsed;
            if (lastPreflightRequest.IsRunning && remaining > TimeSpan.Zero)
                await Task.Delay((int)Math.Ceiling(remaining.TotalMilliseconds)).ConfigureAwait(false);
            var request = startRequest();
            lastPreflightRequest.Restart();
            return await request.ConfigureAwait(false);
        }

        public async Task<(bool success, bool accepted, EntityTagHeaderValue etag)> CheckZipAsync(string url,
            Func<List<RemoteArchiveEntry>, bool> zipFilter)
        {
            string error;
            try
            {
                var (fileId, resourceKey) = ParseLink(url);
                var file = await RunPreflightRequest(() => RequestMetadataAsync(
                    $"/{Uri.EscapeDataString(fileId)}?fields=id,name,size&supportsAllDrives=true", fileId, resourceKey));
                var length = file.Value<long?>("size");
                var extension = Path.GetExtension(file.Value<string>("name") ?? "").ToLowerInvariant();
                if (file.Value<string>("id") != fileId || !extension.IsZip()
                    || length is null || length <= 0)
                    throw new InvalidDataException("Unsupported image ZIP metadata or archive size.");
                EntityTagHeaderValue etag = null;
                var entries = await Task.Run(() => Pawchive.HttpArchiveEntriesReader.ReadArchiveEntries(length.Value, extension, (from, to, _) => RunPreflightRequest(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    using var request = new HttpRequestMessage(HttpMethod.Get,
                        $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true");
                    if (etag is not null)
                        request.Headers.IfRange = new RangeConditionHeaderValue(etag);
                    if (!String.IsNullOrWhiteSpace(resourceKey))
                        request.Headers.Add("X-Goog-Drive-Resource-Keys", $"{fileId}/{resourceKey}");
                    return await Pawchive.HttpArchiveEntriesReader.ReadRange(httpClient, request, from, to, length.Value, timeout.Token, response =>
                    {
                        if (etag is not null && !etag.Equals(response.Headers.ETag))
                            throw new IOException("Google Drive ZIP changed during inspection.");
                        if (response.Headers.ETag is { IsWeak: false } tag)
                            etag = tag;
                    });
                })));
                if (!zipFilter(entries))
                {
                    if (zipFilter == PostDownloadPolicy.IsMediaArchive)
                        Console.WriteLine($"[GoogleDrive] Skip ZIP containing no images or videos, or encrypted entries: {url}");
                    else
                        Console.WriteLine($"[GoogleDrive] Skip ZIP containing no images, non-image files or encrypted entries: {url}");
                    return (true, false, etag);
                }
                if (length > ArchiveExtractor.MaxArchiveBytes)
                    throw new InvalidDataException("Unsupported image ZIP metadata or archive size.");
                return (true, true, etag);
            }
            catch (HttpRequestException e) { error = e.Message; }
            catch (InvalidDataException e) { error = e.Message; }
            catch (IOException e) { error = e.Message; }
            catch (JsonException e) { error = e.Message; }
            catch (ArgumentException e) { error = e.Message; }
            catch (NotSupportedException e) { error = e.Message; }
            catch (SharpCompress.Common.SharpCompressException e) { error = e.Message; }
            catch (OperationCanceledException e) { error = e.Message; }
            catch (ObjectDisposedException e) when (e.ObjectName == typeof(HttpClient).FullName) { error = e.Message; }
            catch (OverflowException e) { error = e.Message; }
            Console.Error.WriteLine($"[GoogleDrive] Image ZIP rejected {url}: {error}");
            return (false, false, null);
        }

        private async Task<JObject> RequestMetadataAsync(string path, string fileId, string resourceKey)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/drive/v3/files" + path);
            if (!string.IsNullOrWhiteSpace(resourceKey))
                request.Headers.Add("X-Goog-Drive-Resource-Keys", $"{fileId}/{resourceKey}");
            using var response = await httpClient.SendAsync(request).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                try
                {
                    var error = JObject.Parse(content)["error"] as JObject;
                    if (response.StatusCode == HttpStatusCode.NotFound &&
                        error?.Value<int?>("code") == (int)HttpStatusCode.NotFound &&
                        error.Value<string>("message")?.StartsWith("File not found:", StringComparison.Ordinal) == true &&
                        error["errors"] is JArray errors && errors.Any(x =>
                            x is JObject detail && detail.Value<string>("reason") == "notFound" &&
                            detail.Value<string>("message")?.StartsWith("File not found:", StringComparison.Ordinal) == true))
                        throw new GoogleDriveResourceUnavailableException(response.StatusCode, content);
                }
                catch (JsonException)
                {
                }
                throw new HttpRequestException($"Google Drive HTTP {(int)response.StatusCode}: {content}",
                    null, response.StatusCode);
            }
            return JObject.Parse(content);
        }

        public override async Task WaitForAll()
        {
            Task[] tasks;
            lock (downloading)
                tasks = downloading.ToArray();
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // DownloadTask has already logged each failure.
            }
            finally
            {
                lock (downloading)
                    foreach (var task in tasks)
                        downloading.Remove(task);
            }
        }

        private async Task DownloadTask(string fileId, string path, string resourceKey, Func<List<RemoteArchiveEntry>, bool> zipFilter)
        {
            await downloadLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (File.Exists(path))
                    return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromHours(1));
                await DownloadAsync(fileId, path, resourceKey, timeout.Token, zipFilter).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[GoogleDrive] Fail to download {fileId}: {e.Message}");
                throw;
            }
            finally
            {
                downloadLock.Release();
            }
        }

        // https://developers.google.com/workspace/drive/api/guides/manage-downloads
        private async Task DownloadAsync(string fileId, string path, string resourceKey, CancellationToken cancellationToken,
            Func<List<RemoteArchiveEntry>, bool> zipFilter)
        {
            EntityTagHeaderValue etag = null;
            if (zipFilter != null)
            {
                var url = $"https://drive.google.com/file/d/{fileId}/view";
                if (!String.IsNullOrWhiteSpace(resourceKey))
                    url += "?resourcekey=" + Uri.EscapeDataString(resourceKey);
                var check = await CheckZipAsync(url, zipFilter).ConfigureAwait(false);
                if (!check.success || !check.accepted)
                    return;
                etag = check.etag;
            }
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true");
            if (etag is not null)
                request.Headers.IfMatch.Add(etag);
            if (!string.IsNullOrWhiteSpace(resourceKey))
                request.Headers.Add("X-Goog-Drive-Resource-Keys", $"{fileId}/{resourceKey}");

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new HttpRequestException($"Google Drive HTTP {(int)response.StatusCode}: {error}",
                    null, response.StatusCode);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".gdrive.part";
            try
            {
                // Only expose the final file after the response has been copied completely.
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    await response.Content.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    if (response.Content.Headers.ContentLength is long length && output.Length != length)
                        throw new IOException($"Google Drive size mismatch: expected {length}, received {output.Length}.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryPath, path);
            }
            finally
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"[GoogleDrive] Failed to remove temporary file: {e.Message}");
                }
            }
        }

        public void Dispose()
        {
            httpClient.Dispose();
            downloadLock.Dispose();
        }
    }
}
