using Migurdex.Shared.Infrastructure;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;

namespace Migurdex.Core.Interop;

public class RustHttpMessageHandler : HttpMessageHandler
{
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<HttpResponseMessage>> _pendingRequests =
        new();

    private static long _taskIdCounter;

    private static readonly unsafe delegate* unmanaged<FfiResponse, void> _onResponseCallback = &OnResponseReceived;

    [UnmanagedCallersOnly]
    private static unsafe void OnResponseReceived(FfiResponse response)
    {
        if (!_pendingRequests.TryRemove(response.TaskId, out var tcs))
        {
            if (response.ErrorPtr != null && response.ErrorLen > 0)
            {
                RustBridge.FreeBuffer(response.ErrorPtr, response.ErrorLen);
            }

            if (response.Headers != null && response.HeadersLen > 0)
            {
                RustBridge.FreeHeaders(response.Headers, response.HeadersLen);
            }

            if (response.BodyPtr != null && response.BodyLen > 0)
            {
                RustBridge.FreeBuffer(response.BodyPtr, response.BodyLen);
            }

            return;
        }

        HttpResponseMessage? httpResponse = null;
        RustNativeStream? ownedStream = null;
        try
        {
            if (response.ErrorPtr != null && response.ErrorLen > 0)
            {
                var err = Encoding.UTF8.GetString(
                    new ReadOnlySpan<byte>(response.ErrorPtr, (int) response.ErrorLen));
                RustBridge.FreeBuffer(response.ErrorPtr, response.ErrorLen);
                tcs.TrySetException(new HttpRequestException($"Rust side error: {err}"));

                return;
            }

            if (response.BodyPtr != null && response.BodyLen > 0)
            {
                try
                {
                    ownedStream = new RustNativeStream(response.BodyPtr, response.BodyLen, &RustBridge.FreeBufferUnmanaged);
                }
                catch
                {
                    RustBridge.FreeBuffer(response.BodyPtr, response.BodyLen);
                    throw;
                }
            }

            List<(string Key, string Value)>? parsedHeaders = null;
            if (response.Headers != null && response.HeadersLen > 0)
            {
                try
                {
                    parsedHeaders = [];
                    var headersSpan = new ReadOnlySpan<FfiHeader>(response.Headers, (int) response.HeadersLen);
                    for (var i = 0; i < headersSpan.Length; i++)
                    {
                        var h = headersSpan[i];
                        parsedHeaders.Add((
                            Encoding.UTF8.GetString(new ReadOnlySpan<byte>(h.KeyPtr, (int) h.KeyLen)),
                            Encoding.UTF8.GetString(new ReadOnlySpan<byte>(h.ValuePtr, (int) h.ValueLen))));
                    }
                }
                finally
                {
                    RustBridge.FreeHeaders(response.Headers, response.HeadersLen);
                }
            }

            httpResponse = new HttpResponseMessage((HttpStatusCode) response.Status);
            if (ownedStream is not null)
            {
                httpResponse.Content = new StreamContent(ownedStream);
                ownedStream = null;
            }
            else
            {
                httpResponse.Content = new EmptyContent();
            }

            if (parsedHeaders is not null)
            {
                foreach (var (key, val) in parsedHeaders)
                {
                    if (!httpResponse.Headers.TryAddWithoutValidation(key, val))
                    {
                        httpResponse.Content.Headers.TryAddWithoutValidation(key, val);
                    }
                }
            }

            if (!tcs.TrySetResult(httpResponse))
            {
                httpResponse.Dispose();
            }
            httpResponse = null;
        }
        catch (Exception ex)
        {
            httpResponse?.Dispose();
            ownedStream?.Dispose();
            tcs.TrySetException(ex);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken                                                           cancellationToken)
    {
        var taskId = Interlocked.Increment(ref _taskIdCounter);
        var tcs    = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[taskId] = tcs;

        var bodyBytes = Array.Empty<byte>();
        if (request.Content != null)
        {
            bodyBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        var urlBytes    = Encoding.UTF8.GetBytes(request.RequestUri?.AbsoluteUri ?? string.Empty);
        var methodBytes = Encoding.UTF8.GetBytes(request.Method.Method);

        var requestHeaders = new List<(byte[] Key, byte[] Val)>();

        ExtractHeaders(request.Headers, requestHeaders);

        if (request.Content != null)
        {
            ExtractHeaders(request.Content.Headers, requestHeaders);
        }

        var noFollow = false;
        if (request.Options.TryGetValue(RustHttpOptions.NoFollowKey, out var nfValue))
        {
            noFollow = nfValue;
        }
        else if (request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("NoFollow"), out var legacyNf))
        {
            noFollow = legacyNf;
        }

        var skipCertVerify = false;
        if (request.Options.TryGetValue(RustHttpOptions.SkipCertVerifyKey, out var scvValue))
        {
            skipCertVerify = scvValue;
        }
        else if (request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("SkipCertVerify"), out var legacyScv))
        {
            skipCertVerify = legacyScv;
        }

        var noDefaultHeaders = false;
        if (request.Options.TryGetValue(RustHttpOptions.NoDefaultHeadersKey, out var ndhValue))
        {
            noDefaultHeaders = ndhValue;
        }

        string? emulation = null;
        if (request.Options.TryGetValue(RustHttpOptions.EmulationKey, out var emuValue))
        {
            emulation = emuValue;
        }
        else if (request.Options.TryGetValue(new HttpRequestOptionsKey<string>("Emulation"), out var legacyEmu))
        {
            emulation = legacyEmu;
        }

        var emuBytes = !string.IsNullOrEmpty(emulation) ? Encoding.UTF8.GetBytes(emulation) : Array.Empty<byte>();

        unsafe
        {
            fixed (byte* urlPtr = urlBytes)
            fixed (byte* methodPtr = methodBytes)
            fixed (byte* bodyPtr = bodyBytes)
            fixed (byte* emuPtr = emuBytes)
            {
                var ffiHeaders = new FfiHeader[requestHeaders.Count];
                var pinCache = new Dictionary<byte[], GCHandle>(ReferenceEqualityComparer.Instance);
                var handles = new List<GCHandle>(requestHeaders.Count * 2);

                try
                {
                    for (var i = 0; i < requestHeaders.Count; i++)
                    {
                        var hKey = requestHeaders[i].Key;
                        var hVal = requestHeaders[i].Val;

                        if (!pinCache.TryGetValue(hKey, out var pinKey))
                        {
                            pinKey = GCHandle.Alloc(hKey, GCHandleType.Pinned);
                            pinCache[hKey] = pinKey;
                            handles.Add(pinKey);
                        }

                        if (!pinCache.TryGetValue(hVal, out var pinVal))
                        {
                            pinVal = GCHandle.Alloc(hVal, GCHandleType.Pinned);
                            pinCache[hVal] = pinVal;
                            handles.Add(pinVal);
                        }

                        ffiHeaders[i] = new FfiHeader
                        {
                            KeyPtr   = (byte*) pinKey.AddrOfPinnedObject(),
                            KeyLen   = (nuint) hKey.Length,
                            ValuePtr = (byte*) pinVal.AddrOfPinnedObject(),
                            ValueLen = (nuint) hVal.Length
                        };
                    }

                    var reqOptions = new FfiRequestOptions[]
                    {
                        new()
                        {
                            NoFollow         = noFollow,
                            SkipCertVerify   = skipCertVerify,
                            NoDefaultHeaders = noDefaultHeaders,
                            EmulationPtr     = emuBytes.Length > 0 ? emuPtr : (byte*) 0,
                            EmulationLen     = (nuint) emuBytes.Length
                        }
                    };

                    fixed (FfiHeader* ffiHeadersPtr = ffiHeaders)
                    fixed (FfiRequestOptions* optionsPtr = reqOptions)
                    {
                        RustBridge.SendAsync(
                            taskId,
                            urlPtr,
                            (nuint) urlBytes.Length,
                            methodPtr,
                            (nuint) methodBytes.Length,
                            ffiHeaders.Length > 0 ? ffiHeadersPtr : (FfiHeader*) 0,
                            (nuint) ffiHeaders.Length,
                            bodyBytes.Length > 0 ? bodyPtr : (byte*) 0,
                            (nuint) bodyBytes.Length,
                            optionsPtr,
                            _onResponseCallback
                        );
                    }
                }
                finally
                {
                    foreach (var handle in handles)
                    {
                        if (handle.IsAllocated)
                        {
                            handle.Free();
                        }
                    }
                }
            }
        }

        await using (cancellationToken.Register(() =>
                     {
                         if (_pendingRequests.TryRemove(taskId, out var pendingTcs))
                         {
                             pendingTcs.TrySetCanceled(cancellationToken);
                         }
                     }))
        {
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    internal static void ExtractHeaders(HttpHeaders? headers,
        List<(byte[] Key, byte[] Val)>               targetList)
    {
        if (headers == null)
        {
            return;
        }

        foreach (var header in headers.NonValidated)
        {
            if (header.Value.Count == 0)
            {
                continue;
            }

            var keyBytes = Encoding.UTF8.GetBytes(header.Key);
            var joined   = header.Value.ToString();
            targetList.Add((keyBytes, Encoding.UTF8.GetBytes(joined)));
        }
    }

    private class EmptyContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;

            return true;
        }
    }
}
