using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Rendering.Internal;
using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering;

/// <summary>
/// The Direct3D 12 <see cref="IImageAdjustmentProcessor"/>: bakes a <see cref="GpuAdjustmentStack"/> and an optional gain map
/// (at a given display headroom) into a full-resolution image with the same shader code the canvas uses for the live
/// preview, and computes the Adjust Color histogram with a compute shader. Large images are processed in 1024 × 1024 blocks
/// (with a one-pixel apron for the sharpening neighbourhood), so any size the CPU can hold works.
/// </summary>
/// <remarks>
/// <para>Output formats follow <see cref="CpuImageAdjustmentProcessor"/>: identity → exact clone; float sources keep their
/// format; 8-bit sources with an applied gain map become <see cref="PixelFormatKind.Rgba16Float"/>; Gray8 becomes
/// <see cref="PixelFormatKind.Bgra8Straight"/> and Gray16 <see cref="PixelFormatKind.Rgba16Straight"/>; other integer sources
/// keep their format. Values above 1.0 are never clipped in
/// float outputs.</para>
/// <para>When the GPU path fails (no device, device removed twice, shader or allocation failure) the call falls back to
/// <see cref="CpuImageAdjustmentProcessor"/> and logs a warning, so callers always get a result. GPU work is serialised;
/// the methods are thread-safe.</para>
/// </remarks>
public sealed unsafe class GpuImageAdjustmentProcessor : IImageAdjustmentProcessor, IDisposable
{
    /// <summary>The edge length of a processing block in pixels.</summary>
    public const int BlockSize = 1024;

    private const int Apron = 1;
    private const int SourceSrvIndex = 0;
    private const int GainMapSrvIndex = 1;
    private const int OutputUavIndex = 2;
    private const int DescriptorCount = 3;
    private const int ConstantsBytes = 4096;

    private readonly Lock _sync = new();
    private readonly D3D12DeviceProvider _provider;
    private readonly CpuImageAdjustmentProcessor _fallback = new();
    private readonly ILogger _logger;
    private GpuState? _state;
    private bool _disposed;

    /// <summary>Creates the processor on the shared device. GPU resources are created on first use.</summary>
    /// <param name="provider">The device provider.</param>
    /// <param name="logger">The logger.</param>
    public GpuImageAdjustmentProcessor(D3D12DeviceProvider provider, ILogger<GpuImageAdjustmentProcessor>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _provider.DeviceRemoving += OnDeviceRemoving;
    }

    /// <summary>Gets whether the last <see cref="Apply"/> or <see cref="ComputeHistogram"/> ran on the GPU (false after a CPU fallback).</summary>
    public bool LastOperationUsedGpu { get; private set; }

    /// <inheritdoc />
    public Task<ImageFrameBuffer> ApplyAsync(ImageFrameBuffer source, GpuAdjustmentStack adjustments, GainMapImage? gainMap, double headroom, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(adjustments);
        return Task.Run(() => Apply(source, adjustments, gainMap, headroom, ct), ct);
    }

    /// <inheritdoc />
    public Task<ImageHistogram> ComputeHistogramAsync(ImageFrameBuffer source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.Run(() => ComputeHistogram(source, ct), ct);
    }

    /// <inheritdoc />
    /// <remarks>The Core rule: <see cref="ImageHistogram.SuggestLevels"/>.</remarks>
    public LevelsSuggestion AutoLevels(ImageHistogram histogram)
    {
        ArgumentNullException.ThrowIfNull(histogram);
        return histogram.SuggestLevels();
    }

    /// <summary>Synchronously bakes the adjustments and the gain map (see <see cref="IImageAdjustmentProcessor.ApplyAsync"/>).</summary>
    /// <param name="source">The source frame.</param>
    /// <param name="adjustments">The adjustment stack.</param>
    /// <param name="gainMap">The gain map covering the whole source, or <see langword="null"/>.</param>
    /// <param name="headroom">The display headroom the gain map is applied for (≥ 1).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The adjusted frame.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="headroom"/> is not finite or below 1.</exception>
    public ImageFrameBuffer Apply(ImageFrameBuffer source, GpuAdjustmentStack adjustments, GainMapImage? gainMap, double headroom, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(adjustments);
        if (!(headroom >= 1.0) || !double.IsFinite(headroom))
        {
            throw new ArgumentOutOfRangeException(nameof(headroom), headroom, "Headroom must be finite and at least 1.");
        }

        var parameters = ColorParamsBuilder.Create(source.Width, source.Height, adjustments, gainMap, headroom, null, false);
        var applyGain = parameters.Has(ColorStage.GainMap);
        if (parameters.IsIdentity)
        {
            LastOperationUsedGpu = false;
            return source.Clone();
        }

        var format = source.Format switch
        {
            PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba32Float => source.Format,
            _ when applyGain && parameters.GainMin.W > 0 => PixelFormatKind.Rgba16Float,
            PixelFormatKind.Gray8 => PixelFormatKind.Bgra8Straight,
            PixelFormatKind.Gray16 => PixelFormatKind.Rgba16Straight,
            _ => source.Format,
        };

        var result = RunOnGpu(() => Bake(source, applyGain ? gainMap : null, parameters, format, ct), "adjustment bake", ct);
        return result ?? _fallback.Apply(source, adjustments, gainMap, headroom, ct);
    }

    /// <summary>Synchronously computes the histogram (see <see cref="IImageAdjustmentProcessor.ComputeHistogramAsync"/>).</summary>
    /// <param name="source">The source frame.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The histogram, identical in definition to <see cref="ImageHistogram.Compute"/>.</returns>
    public ImageHistogram ComputeHistogram(ImageFrameBuffer source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = RunOnGpu(() => Histogram(source, ct), "histogram", ct);
        return result ?? ImageHistogram.Compute(source, ct);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _provider.DeviceRemoving -= OnDeviceRemoving;
            _state?.Dispose();
            _state = null;
        }
    }

    // ---------------------------------------------------------------- GPU execution with recovery and fallback

    private T? RunOnGpu<T>(Func<T> work, string operation, CancellationToken ct)
        where T : class
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            long generation = 0;
            var lost = false;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                try
                {
                    var state = EnsureState();
                    generation = state.Context.Generation;
                    var result = work();
                    LastOperationUsedGpu = true;
                    return result;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt == 0 && DxgiErrors.IsDeviceLoss(ex))
                {
                    _logger.LogWarning(ex, "Device loss during the GPU {Operation}; retrying on a new device.", operation);
                    _state?.Dispose();
                    _state = null;
                    lost = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "The GPU {Operation} failed; using the CPU implementation.", operation);
                    _state?.Dispose();
                    _state = null;
                    break;
                }
            }

            if (lost)
            {
                ct.ThrowIfCancellationRequested();
                _provider.HandleDeviceRemoved(generation);
            }
        }

        LastOperationUsedGpu = false;
        return null;
    }

    private void OnDeviceRemoving(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            _state?.Dispose();
            _state = null;
        }
    }

    private GpuState EnsureState()
    {
        var context = _provider.Context;
        if (_state is not null && ReferenceEquals(_state.Context, context))
        {
            return _state;
        }

        _state?.Dispose();
        _state = null;
        _state = new GpuState(context, ShaderCompiler.GetImageComputeShaders());
        return _state;
    }

    // ---------------------------------------------------------------- bake

    private ImageFrameBuffer Bake(ImageFrameBuffer source, GainMapImage? gainMap, ColorParams parameters, PixelFormatKind outputFormat, CancellationToken ct)
    {
        var state = _state!;
        var device = state.Context.Device;
        var width = source.Width;
        var height = source.Height;
        var (sourceFormat, decodeMode, sourceBytesPerPixel) = MapSource(source.Format);
        var textureWidth = Math.Min(width, BlockSize + (2 * Apron));
        var textureHeight = Math.Min(height, BlockSize + (2 * Apron));
        var output = ImageFrameBuffer.Create(width, height, outputFormat, source.DpiX, source.DpiY);
        output.FrameDelay = source.FrameDelay;
        if (width == 0 || height == 0)
        {
            return output;
        }

        using var sourceTexture = CreateTexture(device, sourceFormat, textureWidth, textureHeight, "PreviewClone bake source");
        using var sourceUpload = CreateUploadBuffer(device, UploadSize(sourceBytesPerPixel, textureWidth, textureHeight), "PreviewClone bake source upload");
        using var constants = CreateUploadBuffer(device, ConstantsBytes, "PreviewClone bake constants");
        var outputBytes = (ulong)BlockSize * BlockSize * 16;
        using var outputBuffer = device.CreateCommittedResource(HeapType.Default, ResourceDescription.Buffer(outputBytes, ResourceFlags.AllowUnorderedAccess), ResourceStates.Common);
        outputBuffer.Name = "PreviewClone bake output";
        using var readback = device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(outputBytes), ResourceStates.CopyDest);
        readback.Name = "PreviewClone bake readback";

        ID3D12Resource? gainTexture = null;
        ID3D12Resource? gainUpload = null;
        try
        {
            device.CreateShaderResourceView(sourceTexture, Texture2DSrv(sourceFormat), state.Heap.GetCpuHandle(SourceSrvIndex));
            device.CreateUnorderedAccessView(
                outputBuffer,
                null,
                new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = BlockSize * BlockSize, StructureByteStride = 16 },
                },
                state.Heap.GetCpuHandle(OutputUavIndex));

            var list = state.Begin();
            if (gainMap is not null)
            {
                var map = gainMap.Map;
                if (map.Width > D3D12CanvasRenderer.MaxTextureDimension || map.Height > D3D12CanvasRenderer.MaxTextureDimension)
                {
                    throw new NotSupportedException($"Gain maps larger than {D3D12CanvasRenderer.MaxTextureDimension} pixels are baked on the CPU.");
                }

                var (gainFormat, gainBytesPerPixel) = MapGainMap(map.Format);
                gainTexture = CreateTexture(device, gainFormat, map.Width, map.Height, "PreviewClone bake gain map");
                gainUpload = CreateUploadBuffer(device, UploadSize(gainBytesPerPixel, map.Width, map.Height), "PreviewClone bake gain-map upload");
                RecordUpload(list, gainTexture, gainUpload, map, 0, 0, map.Width, map.Height, gainFormat, gainBytesPerPixel);
                list.ResourceBarrierTransition(gainTexture, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource);
                device.CreateShaderResourceView(gainTexture, Texture2DSrv(gainFormat), state.Heap.GetCpuHandle(GainMapSrvIndex));
            }
            else
            {
                device.CreateShaderResourceView(null, Texture2DSrv(Format.R8G8B8A8_UNorm), state.Heap.GetCpuHandle(GainMapSrvIndex));
            }

            var sourceInCopyDest = true;
            var pixels = new float[BlockSize * 4];
            for (var by = 0; by < height; by += BlockSize)
            {
                for (var bx = 0; bx < width; bx += BlockSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var blockWidth = Math.Min(BlockSize, width - bx);
                    var blockHeight = Math.Min(BlockSize, height - by);
                    var ux0 = Math.Max(0, bx - Apron);
                    var uy0 = Math.Max(0, by - Apron);
                    var uploadWidth = Math.Min(width, bx + blockWidth + Apron) - ux0;
                    var uploadHeight = Math.Min(height, by + blockHeight + Apron) - uy0;

                    if (!sourceInCopyDest)
                    {
                        list.ResourceBarrierTransition(sourceTexture, ResourceStates.NonPixelShaderResource, ResourceStates.CopyDest);
                    }

                    RecordUpload(list, sourceTexture, sourceUpload, source, ux0, uy0, uploadWidth, uploadHeight, sourceFormat, sourceBytesPerPixel);
                    list.ResourceBarrierTransition(sourceTexture, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource);
                    sourceInCopyDest = false;

                    var bake = new BakeConstants
                    {
                        Color = parameters,
                        RegionX = bx - ux0,
                        RegionY = by - uy0,
                        RegionWidth = blockWidth,
                        RegionHeight = blockHeight,
                        BoundsWidth = uploadWidth,
                        BoundsHeight = uploadHeight,
                        ImageOriginX = ux0,
                        ImageOriginY = uy0,
                        ImageSize = new System.Numerics.Vector4(width, height, 0, 0),
                        DecodeMode = (uint)decodeMode,
                        OutputStride = (uint)blockWidth,
                    };
                    WriteConstants(constants, bake);

                    list.ResourceBarrierTransition(outputBuffer, ResourceStates.Common, ResourceStates.UnorderedAccess);
                    BindCompute(list, state, state.Pipeline.AdjustPipeline, constants);
                    list.Dispatch(
                        (uint)((blockWidth + ImageComputePipeline.AdjustGroupSize - 1) / ImageComputePipeline.AdjustGroupSize),
                        (uint)((blockHeight + ImageComputePipeline.AdjustGroupSize - 1) / ImageComputePipeline.AdjustGroupSize),
                        1);
                    list.ResourceBarrierTransition(outputBuffer, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
                    list.CopyBufferRegion(readback, 0, outputBuffer, 0, (ulong)blockWidth * (ulong)blockHeight * 16);
                    list.ResourceBarrierTransition(outputBuffer, ResourceStates.CopySource, ResourceStates.Common);
                    state.ExecuteAndWait();

                    var mapped = (float*)readback.Map<byte>(0);
                    try
                    {
                        for (var y = 0; y < blockHeight; y++)
                        {
                            new ReadOnlySpan<float>(mapped + ((long)y * blockWidth * 4), blockWidth * 4).CopyTo(pixels);
                            WriteOutputRow(output, bx, by + y, pixels.AsSpan(0, blockWidth * 4));
                        }
                    }
                    finally
                    {
                        readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
                    }

                    list = state.Begin();
                }
            }

            state.Abandon();
            return output;
        }
        finally
        {
            gainUpload?.Dispose();
            gainTexture?.Dispose();
        }
    }

    // ---------------------------------------------------------------- histogram

    private ImageHistogram Histogram(ImageFrameBuffer source, CancellationToken ct)
    {
        var state = _state!;
        var device = state.Context.Device;
        var width = source.Width;
        var height = source.Height;
        var counters = new long[ImageComputePipeline.HistogramCounterCount];
        if (width > 0 && height > 0)
        {
            var (sourceFormat, _, sourceBytesPerPixel) = MapSource(source.Format);
            var kind = source.Format switch
            {
                PixelFormatKind.Bgra8Straight or PixelFormatKind.Rgba16Straight => HistogramSourceKind.BgraStraight,
                PixelFormatKind.Bgra8Premultiplied => HistogramSourceKind.BgraPremultiplied,
                PixelFormatKind.Gray8 or PixelFormatKind.Gray16 => HistogramSourceKind.Gray,
                _ => HistogramSourceKind.FloatPremultiplied,
            };
            var textureWidth = Math.Min(width, BlockSize);
            var textureHeight = Math.Min(height, BlockSize);
            var counterBytes = (ulong)ImageComputePipeline.HistogramCounterCount * 4;
            using var sourceTexture = CreateTexture(device, sourceFormat, textureWidth, textureHeight, "PreviewClone histogram source");
            using var sourceUpload = CreateUploadBuffer(device, UploadSize(sourceBytesPerPixel, textureWidth, textureHeight), "PreviewClone histogram upload");
            using var constants = CreateUploadBuffer(device, ConstantsBytes, "PreviewClone histogram constants");
            using var counterBuffer = device.CreateCommittedResource(HeapType.Default, ResourceDescription.Buffer(counterBytes, ResourceFlags.AllowUnorderedAccess), ResourceStates.Common);
            counterBuffer.Name = "PreviewClone histogram counters";
            using var readback = device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(counterBytes), ResourceStates.CopyDest);
            readback.Name = "PreviewClone histogram readback";

            device.CreateShaderResourceView(sourceTexture, Texture2DSrv(sourceFormat), state.Heap.GetCpuHandle(SourceSrvIndex));
            device.CreateShaderResourceView(null, Texture2DSrv(Format.R8G8B8A8_UNorm), state.Heap.GetCpuHandle(GainMapSrvIndex));
            device.CreateUnorderedAccessView(
                counterBuffer,
                null,
                new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = (uint)ImageComputePipeline.HistogramCounterCount, StructureByteStride = 4 },
                },
                state.Heap.GetCpuHandle(OutputUavIndex));

            var histogramConstants = new HistogramConstants { Kind = (uint)kind };
            for (var i = 0; i < 256; i++)
            {
                histogramConstants.Lut[i] = ColorSpaces.SrgbByteToLinear((byte)i);
                histogramConstants.Thresholds[i] = ImageComputePipeline.BinThresholds[i];
            }

            var sourceInCopyDest = true;
            var list = state.Begin();
            for (var by = 0; by < height; by += BlockSize)
            {
                for (var bx = 0; bx < width; bx += BlockSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var blockWidth = Math.Min(BlockSize, width - bx);
                    var blockHeight = Math.Min(BlockSize, height - by);
                    if (!sourceInCopyDest)
                    {
                        list.ResourceBarrierTransition(sourceTexture, ResourceStates.NonPixelShaderResource, ResourceStates.CopyDest);
                    }

                    RecordUpload(list, sourceTexture, sourceUpload, source, bx, by, blockWidth, blockHeight, sourceFormat, sourceBytesPerPixel);
                    list.ResourceBarrierTransition(sourceTexture, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource);
                    sourceInCopyDest = false;

                    histogramConstants.RegionWidth = blockWidth;
                    histogramConstants.RegionHeight = blockHeight;
                    WriteConstants(constants, histogramConstants);
                    list.ResourceBarrierTransition(counterBuffer, ResourceStates.Common, ResourceStates.UnorderedAccess);
                    BindCompute(list, state, state.Pipeline.HistogramPipeline, constants);
                    list.Dispatch(
                        (uint)((blockWidth + ImageComputePipeline.HistogramGroupSize - 1) / ImageComputePipeline.HistogramGroupSize),
                        (uint)((blockHeight + ImageComputePipeline.HistogramGroupSize - 1) / ImageComputePipeline.HistogramGroupSize),
                        1);
                    list.ResourceBarrierTransition(counterBuffer, ResourceStates.UnorderedAccess, ResourceStates.Common);
                    state.ExecuteAndWait();
                    list = state.Begin();
                }
            }

            list.ResourceBarrierTransition(counterBuffer, ResourceStates.Common, ResourceStates.CopySource);
            list.CopyBufferRegion(readback, 0, counterBuffer, 0, counterBytes);
            list.ResourceBarrierTransition(counterBuffer, ResourceStates.CopySource, ResourceStates.Common);
            state.ExecuteAndWait();
            var mapped = (uint*)readback.Map<byte>(0);
            try
            {
                for (var i = 0; i < counters.Length; i++)
                {
                    counters[i] = mapped[i];
                }
            }
            finally
            {
                readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
            }
        }

        const int bins = ImageHistogram.BinCount;
        return new ImageHistogram(
            counters[..bins],
            counters[bins..(2 * bins)],
            counters[(2 * bins)..(3 * bins)],
            counters[(3 * bins)..(4 * bins)],
            counters[4 * bins],
            counters[(4 * bins) + 1],
            counters[(4 * bins) + 2],
            counters[(4 * bins) + 3]);
    }

    // ---------------------------------------------------------------- helpers

    private static (Format Format, CompositeMode Mode, int BytesPerPixel) MapSource(PixelFormatKind format)
        => format switch
        {
            PixelFormatKind.Bgra8Premultiplied => (Format.B8G8R8A8_UNorm, CompositeMode.BgraPremultipliedSrgb, 4),
            PixelFormatKind.Bgra8Straight => (Format.B8G8R8A8_UNorm, CompositeMode.BgraStraightSrgb, 4),
            PixelFormatKind.Gray8 => (Format.R8_UNorm, CompositeMode.GraySrgb, 1),
            PixelFormatKind.Rgba16Straight => (Format.R16G16B16A16_UNorm, CompositeMode.BgraStraightSrgb, 8),
            PixelFormatKind.Gray16 => (Format.R16_UNorm, CompositeMode.GraySrgb, 2),
            PixelFormatKind.Rgba16Float => (Format.R16G16B16A16_Float, CompositeMode.LinearPremultiplied, 8),
            PixelFormatKind.Rgba32Float => (Format.R32G32B32A32_Float, CompositeMode.LinearPremultiplied, 16),
            _ => throw new NotSupportedException($"Pixel format {format} is not supported by the GPU processor."),
        };

    private static (Format Format, int BytesPerPixel) MapGainMap(PixelFormatKind format)
        => format switch
        {
            PixelFormatKind.Gray8 => (Format.R8_UNorm, 1),
            PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight => (Format.B8G8R8A8_UNorm, 4),
            PixelFormatKind.Rgba16Float => (Format.R16G16B16A16_Float, 8),
            PixelFormatKind.Rgba32Float => (Format.R32G32B32A32_Float, 16),
            _ => throw new NotSupportedException($"Pixel format {format} is not supported for gain maps."),
        };

    private static ShaderResourceViewDescription Texture2DSrv(Format format)
        => new()
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };

    private static ID3D12Resource CreateTexture(ID3D12Device device, Format format, int width, int height, string name)
    {
        var texture = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(format, (uint)width, (uint)height, arraySize: 1, mipLevels: 1),
            ResourceStates.CopyDest);
        texture.Name = name;
        return texture;
    }

    private static ID3D12Resource CreateUploadBuffer(ID3D12Device device, ulong size, string name)
    {
        var buffer = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(size), ResourceStates.GenericRead);
        buffer.Name = name;
        return buffer;
    }

    private static uint RowPitch(int bytesPerPixel, int width)
        => (uint)UploadArena.AlignUp((ulong)(bytesPerPixel * width), D3D12.TextureDataPitchAlignment);

    private static ulong UploadSize(int bytesPerPixel, int width, int height) => (ulong)RowPitch(bytesPerPixel, width) * (ulong)height;

    /// <summary>Copies a rectangle of <paramref name="buffer"/> into the upload buffer and records its copy to texel (0, 0).</summary>
    private static void RecordUpload(
        ID3D12GraphicsCommandList list,
        ID3D12Resource texture,
        ID3D12Resource upload,
        ImageFrameBuffer buffer,
        int x,
        int y,
        int width,
        int height,
        Format format,
        int bytesPerPixel)
    {
        var rowPitch = RowPitch(bytesPerPixel, width);
        var mapped = upload.Map<byte>(0);
        try
        {
            var rowBytes = width * bytesPerPixel;
            var sourceOffset = x * buffer.BytesPerPixel;
            for (var row = 0; row < height; row++)
            {
                buffer.GetRowReadOnly(y + row).Slice(sourceOffset, rowBytes).CopyTo(new Span<byte>(mapped + ((long)row * rowPitch), rowBytes));
            }
        }
        finally
        {
            upload.Unmap(0);
        }

        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, (uint)width, (uint)height, 1, rowPitch),
        };
        list.CopyTextureRegion(new TextureCopyLocation(texture, 0), 0, 0, 0, new TextureCopyLocation(upload, footprint), null);
    }

    private static void WriteConstants<T>(ID3D12Resource constants, in T value)
        where T : unmanaged
    {
        var mapped = constants.Map<byte>(0);
        try
        {
            *(T*)mapped = value;
        }
        finally
        {
            constants.Unmap(0);
        }
    }

    private static void BindCompute(ID3D12GraphicsCommandList list, GpuState state, ID3D12PipelineState pipeline, ID3D12Resource constants)
    {
        list.SetComputeRootSignature(state.Pipeline.RootSignature);
        list.SetPipelineState(pipeline);
        list.SetDescriptorHeaps(state.Heap.Heap);
        list.SetComputeRootConstantBufferView(ImageComputePipeline.ConstantsParameter, constants.GPUVirtualAddress);
        list.SetComputeRootDescriptorTable(ImageComputePipeline.SourceParameter, state.Heap.GetGpuHandle(SourceSrvIndex));
        list.SetComputeRootDescriptorTable(ImageComputePipeline.GainMapParameter, state.Heap.GetGpuHandle(GainMapSrvIndex));
        list.SetComputeRootDescriptorTable(ImageComputePipeline.OutputParameter, state.Heap.GetGpuHandle(OutputUavIndex));
    }

    /// <summary>Writes straight linear RGBA floats into the output frame, like Core's <c>PixelRows.Write</c>.</summary>
    private static void WriteOutputRow(ImageFrameBuffer output, int x0, int y, ReadOnlySpan<float> rgba)
    {
        var row = output.GetRow(y);
        var count = rgba.Length / 4;
        switch (output.Format)
        {
            case PixelFormatKind.Rgba16Float:
                var halves = MemoryMarshal.Cast<byte, Half>(row).Slice(x0 * 4, count * 4);
                for (var i = 0; i < halves.Length; i += 4)
                {
                    var a = rgba[i + 3];
                    halves[i] = (Half)(rgba[i] * a);
                    halves[i + 1] = (Half)(rgba[i + 1] * a);
                    halves[i + 2] = (Half)(rgba[i + 2] * a);
                    halves[i + 3] = (Half)a;
                }

                break;
            case PixelFormatKind.Rgba32Float:
                var floats = MemoryMarshal.Cast<byte, float>(row).Slice(x0 * 4, count * 4);
                for (var i = 0; i < floats.Length; i += 4)
                {
                    var a = rgba[i + 3];
                    floats[i] = rgba[i] * a;
                    floats[i + 1] = rgba[i + 1] * a;
                    floats[i + 2] = rgba[i + 2] * a;
                    floats[i + 3] = a;
                }

                break;
            case PixelFormatKind.Rgba16Straight:
                var values = MemoryMarshal.Cast<byte, ushort>(row).Slice(x0 * 4, count * 4);
                for (var i = 0; i < values.Length; i += 4)
                {
                    values[i] = SixteenBitPixels.FromLinear(rgba[i]);
                    values[i + 1] = SixteenBitPixels.FromLinear(rgba[i + 1]);
                    values[i + 2] = SixteenBitPixels.FromLinear(rgba[i + 2]);
                    values[i + 3] = float.IsNaN(rgba[i + 3]) ? (ushort)0 : (ushort)Math.Clamp(MathF.Round(rgba[i + 3] * 65535f, MidpointRounding.AwayFromZero), 0f, 65535f);
                }

                break;
            case PixelFormatKind.Bgra8Straight:
            case PixelFormatKind.Bgra8Premultiplied:
                var premultiply = output.Format == PixelFormatKind.Bgra8Premultiplied;
                var bytes = row.Slice(x0 * 4, count * 4);
                for (var i = 0; i < bytes.Length; i += 4)
                {
                    var unit = rgba[i + 3];
                    var a = float.IsNaN(unit) ? (byte)0 : (byte)Math.Clamp(MathF.Round(unit * 255f, MidpointRounding.AwayFromZero), 0f, 255f);
                    var r = ColorSpaces.LinearToSrgbByte(rgba[i]);
                    var g = ColorSpaces.LinearToSrgbByte(rgba[i + 1]);
                    var b = ColorSpaces.LinearToSrgbByte(rgba[i + 2]);
                    if (premultiply && a < 255)
                    {
                        r = (byte)(((r * a) + 127) / 255);
                        g = (byte)(((g * a) + 127) / 255);
                        b = (byte)(((b * a) + 127) / 255);
                    }

                    bytes[i] = b;
                    bytes[i + 1] = g;
                    bytes[i + 2] = r;
                    bytes[i + 3] = a;
                }

                break;
            default:
                throw new NotSupportedException($"Output format {output.Format} is not supported.");
        }
    }

    // ---------------------------------------------------------------- per-device state

    /// <summary>The command list, fence, descriptor heap and pipelines of one device generation.</summary>
    private sealed class GpuState : IDisposable
    {
        private readonly ID3D12CommandAllocator _allocator;
        private readonly ID3D12Fence _fence;
        private readonly AutoResetEvent _event = new(false);
        private ulong _nextFenceValue = 1;
        private bool _open;

        public GpuState(D3D12DeviceContext context, ImageComputeShaderSet shaders)
        {
            Context = context;
            var device = context.Device;
            ID3D12CommandAllocator? allocator = null;
            ID3D12GraphicsCommandList? list = null;
            ID3D12Fence? fence = null;
            DescriptorAllocator? heap = null;
            try
            {
                Pipeline = new ImageComputePipeline(device, shaders);
                allocator = device.CreateCommandAllocator(CommandListType.Direct);
                allocator.Name = "PreviewClone image compute allocator";
                list = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, allocator, null);
                list.Name = "PreviewClone image compute command list";
                list.Close();
                fence = device.CreateFence(0);
                fence.Name = "PreviewClone image compute fence";
                heap = new DescriptorAllocator(
                    device,
                    DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
                    DescriptorCount,
                    shaderVisible: true,
                    DescriptorCount,
                    "PreviewClone image compute heap");
            }
            catch
            {
                heap?.Dispose();
                fence?.Dispose();
                list?.Dispose();
                allocator?.Dispose();
                Pipeline?.Dispose();
                _event.Dispose();
                throw;
            }

            _allocator = allocator;
            CommandList = list;
            _fence = fence;
            Heap = heap;
        }

        public D3D12DeviceContext Context { get; }

        public ImageComputePipeline Pipeline { get; } = null!;

        public ID3D12GraphicsCommandList CommandList { get; }

        public DescriptorAllocator Heap { get; }

        /// <summary>Opens a fresh command list (the previous submission has completed; commands recorded by an interrupted operation are discarded).</summary>
        public ID3D12GraphicsCommandList Begin()
        {
            Abandon();
            _allocator.Reset();
            CommandList.Reset(_allocator, null);
            _open = true;
            return CommandList;
        }

        /// <summary>Closes an open command list without submitting it.</summary>
        public void Abandon()
        {
            if (_open)
            {
                CommandList.Close();
                _open = false;
            }
        }

        /// <summary>Submits the open command list and blocks until the GPU finished it.</summary>
        public void ExecuteAndWait()
        {
            CommandList.Close();
            _open = false;
            Context.DirectQueue.ExecuteCommandList(CommandList);
            var value = _nextFenceValue++;
            Context.DirectQueue.Signal(_fence, value).CheckError();
            FenceWait.Wait(Context.Device, _fence, value, _event);
        }

        public void Dispose()
        {
            Abandon();
            Heap.Dispose();
            _fence.Dispose();
            CommandList.Dispose();
            _allocator.Dispose();
            Pipeline.Dispose();
            _event.Dispose();
        }
    }
}
