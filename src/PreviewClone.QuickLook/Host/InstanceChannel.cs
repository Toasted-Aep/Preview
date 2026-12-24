using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace PreviewClone.QuickLook.Host;

/// <summary>What a second start of the App asks the running one to do.</summary>
/// <param name="Files">The files to open, with full paths.</param>
/// <param name="IsBackground">Whether it was started by Windows at sign-in: nothing is to be shown.</param>
/// <param name="Command">A command for automated checks; only accepted when the running App allows them.</param>
public sealed record InstanceRequest(IReadOnlyList<string> Files, bool IsBackground = false, string? Command = null);

[JsonSerializable(typeof(InstanceRequest))]
internal sealed partial class InstanceJson : JsonSerializerContext;

/// <summary>
/// The line between two starts of the App: a named pipe that only the same user can open. The second one hands its files over, gets an
/// answer and ends.
/// </summary>
/// <param name="name">The name of the pipe.</param>
/// <param name="logger">The logger.</param>
public sealed class InstanceChannel(string name, ILogger logger) : IDisposable
{
    private const int LongestRequest = 8 * 1024 * 1024;
    private readonly CancellationTokenSource _stop = new();
    private Task _server = Task.CompletedTask;

    /// <summary>Returns a key that is the same for all starts with the same data folder, and no others.</summary>
    /// <param name="dataRoot">The data folder.</param>
    /// <returns>The key.</returns>
    public static string GetKey(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)).ToUpperInvariant();
        return "PreviewClone-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root + "|" + Environment.UserName)))[..24];
    }

    /// <summary>Answers other starts until <see cref="Dispose"/>.</summary>
    /// <param name="handle">Called for every request, on a pool thread. Its result is sent back.</param>
    public void Listen(Func<InstanceRequest, Task<string>> handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        _server = Task.Run(() => RunAsync(handle, _stop.Token));
    }

    /// <summary>Hands a request to the running App.</summary>
    /// <param name="name">The name of the pipe.</param>
    /// <param name="request">The request.</param>
    /// <param name="timeout">The longest time to wait for the other App.</param>
    /// <returns>Its answer, or <see langword="null"/> when it did not answer.</returns>
    public static async Task<string?> SendAsync(string name, InstanceRequest request, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var limit = new CancellationTokenSource(timeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            await WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request, InstanceJson.Default.InstanceRequest), limit.Token).ConfigureAwait(false);
            return Encoding.UTF8.GetString(await ReadAsync(pipe, limit.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_stop.IsCancellationRequested)
        {
            _stop.Cancel();
            _server.Wait(TimeSpan.FromSeconds(2));
        }
    }

    private async Task RunAsync(Func<InstanceRequest, Task<string>> handle, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                _ = AnswerAsync(pipe, handle, ct); // the next start does not wait for this one
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The pipe for other starts of the App failed; trying again.");
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe, Func<InstanceRequest, Task<string>> handle, CancellationToken ct)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(10)); // for the request; the work itself may take longer
                var request = JsonSerializer.Deserialize(await ReadAsync(pipe, limit.Token).ConfigureAwait(false), InstanceJson.Default.InstanceRequest);
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                if (request?.Files is not null)
                {
                    await WriteAsync(pipe, Encoding.UTF8.GetBytes(await handle(request).ConfigureAwait(false)), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or InvalidDataException)
            {
                logger.LogDebug(ex, "A request of another start could not be read.");
            }
        }
    }

    private static async Task WriteAsync(PipeStream pipe, byte[] data, CancellationToken ct)
    {
        await pipe.WriteAsync(BitConverter.GetBytes(data.Length), ct).ConfigureAwait(false);
        await pipe.WriteAsync(data, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadAsync(PipeStream pipe, CancellationToken ct)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BitConverter.ToInt32(header);
        if (length is < 0 or > LongestRequest)
        {
            throw new InvalidDataException("The request is too long.");
        }

        var data = new byte[length];
        await pipe.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return data;
    }
}
