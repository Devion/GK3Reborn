// Copyright (C) 2026 the GK3Reborn authors.
//
// This program is free software: you can redistribute it and/or modify it under the terms
// of the GNU General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using GK3Reborn.Foundation.Diagnostics;
using GK3Reborn.Rendering.Upscaling;
using Silk.NET.Direct3D12;

namespace GK3Reborn.Rendering.Direct3D12;

/// <summary>
/// The neural rendering network on Direct3D 12, driven straight through NGX.
/// </summary>
public sealed unsafe class D3D12NeuralRenderer : IDisposable
{
    /// <summary>The colour, at the size the room was drawn.</summary>
    private static ReadOnlySpan<byte> Colour => "DLSSNR.Color"u8;

    /// <summary>Where the network writes, at the size the picture is shown.</summary>
    private static ReadOnlySpan<byte> Output => "DLSSNR.Output"u8;

    private readonly Ngx _ngx;
    private readonly NgxParameters _parameters;
    private readonly (uint Width, uint Height) _render;
    private readonly (uint Width, uint Height) _display;
    private readonly bool _highDynamicRange;

    private NeuralUplift _uplift;
    private nint _feature;
    private bool _refused;
    private long _evaluated;
    internal bool Applied => _evaluated > 0 && !_refused;
    private bool _fresh = true;
    private bool _disposed;

    private D3D12NeuralRenderer(
        Ngx ngx,
        NgxParameters parameters,
        (uint Width, uint Height) render,
        (uint Width, uint Height) display,
        bool highDynamicRange,
        NeuralUplift uplift)
    {
        _ngx = ngx;
        _parameters = parameters;
        _render = render;
        _display = display;
        _highDynamicRange = highDynamicRange;
        _uplift = uplift;
    }

    /// <summary>Whether the camera's sample point should be moved a little each frame.</summary>
    public static bool WantsJitter => false;

    /// <summary>Whether the network has given up, and the frame should go another way.</summary>
    public bool Refused => _refused;

    /// <summary>What it is doing, for the startup report.</summary>
    /// <returns>A line naming the network and the two sizes.</returns>
    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"neural rendering{Named(_ngx.Version)}, {_uplift.Summarise()}, " +
        $"{_render.Width}x{_render.Height} to {_display.Width}x{_display.Height}");

    /// <summary>Opens the network for these sizes, or returns null.</summary>
    /// <param name="context">The device.</param>
    /// <param name="runtimes">Where the player put the vendors' files.</param>
    /// <param name="plan">What was asked for.</param>
    /// <param name="render">The size the room is drawn at.</param>
    /// <param name="display">The size it is shown at.</param>
    /// <returns>The renderer, or null when the network is not there or would not start.</returns>
    public static D3D12NeuralRenderer? TryCreate(
        D3D12Context context,
        UpscalerRuntimes? runtimes,
        UpscalePlan plan,
        (uint Width, uint Height) render,
        (uint Width, uint Height) display)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);

        if (!plan.Neural.Enabled)
        {
            return null;
        }

        if (runtimes?.Locate(UpscalerRuntimes.NgxNeuralRendering) is not { Length: > 0 } snippet)
        {
            return null;
        }

        Ngx? ngx = Ngx.TryStart(snippet, (nint)context.Device);

        if (ngx is null)
        {
            return null;
        }

        NgxParameters parameters = ngx.Allocate();

        if (!parameters.Exists)
        {
            ngx.Dispose();
            return null;
        }

        return new D3D12NeuralRenderer(
            ngx, parameters, render, display, plan.HighDynamicRange, plan.Neural.Sane());
    }

    /// <summary>Whether this already does what is being asked for.</summary>
    /// <param name="plan">What is wanted.</param>
    /// <param name="render">The size the room is drawn at.</param>
    /// <param name="display">The size it is shown at.</param>
    /// <returns>True when nothing needs rebuilding.</returns>
    public bool Serves(
        UpscalePlan plan,
        (uint Width, uint Height) render,
        (uint Width, uint Height) display)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_disposed || !plan.Neural.Enabled)
        {
            return false;
        }

        // The two that are built in, and so cannot be changed under a live feature: the sizes
        // decide the network's working memory, and the preset decides which weights it loaded.
        bool built = render == _render &&
                     display == _display &&
                     plan.HighDynamicRange == _highDynamicRange &&
                     plan.Neural.Preset == _uplift.Preset;

        if (!built)
        {
            return false;
        }

        _uplift = plan.Neural.Sane();
        return true;
    }

    /// <summary>Runs the network over one frame.</summary>
    /// <param name="list">The frame's command list.</param>
    /// <param name="colour">The room as drawn, in linear light at render resolution.</param>
    /// <param name="depth">Its depth buffer.</param>
    /// <param name="motion">Where each pixel was a frame ago, in render-resolution pixels.</param>
    /// <param name="output">Where to put the result, at display resolution.</param>
    /// <param name="frame">The rest of what the network is told about this frame.</param>
    /// <returns>True when the network did the work.</returns>
    public bool Record(
        ID3D12GraphicsCommandList4* list,
        D3D12Texture colour,
        D3D12Texture depth,
        D3D12Texture motion,
        D3D12Texture output,
        in StreamlineFrame frame)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(colour);
        ArgumentNullException.ThrowIfNull(depth);
        ArgumentNullException.ThrowIfNull(motion);
        ArgumentNullException.ThrowIfNull(output);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_refused)
        {
            return false;
        }

        if (_feature == 0 && !Build((nint)list))
        {
            return false;
        }

        Describe(_parameters);
        Textures(_parameters, colour, depth, motion, output);
        Strengths(_parameters, frame);

        uint result = _ngx.Evaluate((nint)list, _feature, _parameters);

        if (Ngx.Ok(result))
        {
            if (++_evaluated == 1)
            {
                Log.Info($"DLSS NR: first successful evaluation of feature 18, {Describe()}");
            }
            _fresh = false;
            return true;
        }

        // Once, and then never again for this feature. A network that refuses one frame
        // refuses every frame for the same reason, and a line per frame is not a log.
        _refused = true;

        Log.Warning(
            $"WARNING GK3R3455: neural rendering: evaluation failed 0x{result:X8} " +
            Ngx.Reason(result) + ". Keeping DLSS.");

        return false;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Log.Info($"DLSS NR: successful evaluations of feature 18 = {_evaluated}");

        // The caller waits for the queue before disposing the pipeline, which is what makes
        // this safe: NGX frees the network's working memory here, and freeing memory a queue
        // is still reading is a device loss rather than a leak.
        _ngx.Release(_feature);
        _feature = 0;

        _ngx.Destroy(_parameters);
        _ngx.Dispose();
    }

    /// <summary>
    /// Works out the ratio between the two sizes, when the network asks rather than is told.
    /// </summary>
    /// <param name="parameters">The block being built, which already carries both sizes.</param>
    /// <returns>Success, always: there is nothing here that can fail.</returns>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Ratio(void* parameters)
    {
        if (parameters is null)
        {
            return 0xBAD00005;
        }

        var block = new NgxParameters(parameters);

        uint drawn = 0;
        uint shown = 0;

        block.TryGet("DLSSNR.InputWidth"u8, ref drawn);
        block.TryGet("DLSSNR.OutputWidth"u8, ref shown);

        // Believed only when it could be a pair of window widths with the drawn one no
        // larger. Anything else — nought, a size no display has, the two the wrong way round
        // — means the block did not answer, and one is the ratio that leaves the picture the
        // size it already is rather than a ratio invented from rubbish.
        bool sane = drawn is > 0 and <= 16384 && shown is > 0 and <= 16384 && drawn <= shown;

        float ratio = sane ? (float)drawn / shown : 1f;

        block.Set("DLSSNR.ScalingRatio"u8, ratio);
        block.Set("DLSSNR.Scale"u8, ratio);

        return 1;
    }

    private static string Named(string version) =>
        version is { Length: > 0 } ? " " + version : string.Empty;

    /// <summary>Builds the feature, recording its setting-up onto the frame's list.</summary>
    private bool Build(nint list)
    {
        Describe(_parameters);

        // A rung the caller is not using. The sizes above are the whole of what this network
        // is being asked to scale between, and the ladder would only compute them again — so
        // it is set to the first value the plugin accepts and left alone.
        _parameters.Set("PerfQualityValue"u8, 0);

        // What the network has to know about its inputs before it is built. High dynamic
        // range where the frame carries it; motion at the size the room was drawn, which is
        // what this engine produces; and depth the ordinary way round, near at nought, which
        // is what the camera here is set up for.
        int flags = 0;

        if (_highDynamicRange)
        {
            flags |= 1;
        }

        flags |= 2;

        _parameters.Set("DLSS.Feature.Create.Flags"u8, flags);
        _parameters.Set("DLSSNR.Hint.Render.Preset"u8, (uint)Math.Max(1, _uplift.Preset));

        // One card. Both masks name the same node, which is what a single-adapter engine
        // means by them.
        _parameters.Set("CreationNodeMask"u8, 1u);
        _parameters.Set("VisibilityNodeMask"u8, 1u);

        uint result = _ngx.Create(list, Ngx.FeatureNeuralRendering, _parameters, out _feature);

        if (Ngx.Ok(result) && _feature != 0)
        {
            _fresh = true;

            Log.Info("DLSS NR: feature created (" + Describe() + ").");

            return true;
        }

        _refused = true;
        _feature = 0;

        Log.Warning(
            $"WARNING GK3R3454: neural rendering: creation failed 0x{result:X8} " +
            Ngx.Reason(result) + ". Keeping DLSS.");

        return false;
    }

    /// <summary>The sizes and the ratio, which the network wants at build and at every frame.</summary>
    private void Describe(NgxParameters block)
    {
        block.Set("Width"u8, _render.Width);
        block.Set("Height"u8, _render.Height);
        block.Set("OutWidth"u8, _display.Width);
        block.Set("OutHeight"u8, _display.Height);

        block.Set("DLSSNR.InputWidth"u8, _render.Width);
        block.Set("DLSSNR.InputHeight"u8, _render.Height);
        block.Set("DLSSNR.OutputWidth"u8, _display.Width);
        block.Set("DLSSNR.OutputHeight"u8, _display.Height);
        block.Set("DLSSNR.Output.Width"u8, _display.Width);
        block.Set("DLSSNR.Output.Height"u8, _display.Height);

        // The network's own width and height are the *output* size, not the input one. That
        // asymmetry is the plugin's, not a slip: the two names that read like the input are
        // the pair above.
        block.Set("DLSSNR.Width"u8, _display.Width);
        block.Set("DLSSNR.Height"u8, _display.Height);

        bool scaling = _render != _display;

        block.Set("DLSSNR.Upscaling"u8, scaling ? 1 : 0);
        block.Set(
            "DLSSNRComputeScalingRatioCallback"u8,
            (void*)(delegate* unmanaged[Cdecl]<void*, uint>)&Ratio);

        float ratio = _display.Width > 0 ? (float)_render.Width / _display.Width : 1f;

        block.Set("DLSSNR.ScalingRatio"u8, ratio);
        block.Set("DLSSNR.Scale"u8, ratio);
    }

    /// <summary>This frame's four textures, and the whole of each that is to be used.</summary>
    private static void Textures(
        NgxParameters block,
        D3D12Texture colour,
        D3D12Texture depth,
        D3D12Texture motion,
        D3D12Texture output)
    {
        block.SetResource(Colour, (nint)colour.Handle);
        block.SetResource("DLSSNR.Depth"u8, (nint)depth.Handle);
        block.SetResource("DLSSNR.MVec"u8, (nint)motion.Handle);
        block.SetResource(Output, (nint)output.Handle);

        block.Set("DLSSNR.ColorSubrectBaseX"u8, 0u);
        block.Set("DLSSNR.ColorSubrectBaseY"u8, 0u);
        block.Set("DLSSNR.ColorSubrectWidth"u8, (uint)colour.Width);
        block.Set("DLSSNR.ColorSubrectHeight"u8, (uint)colour.Height);

        block.Set("DLSSNR.DepthSubrectBaseX"u8, 0u);
        block.Set("DLSSNR.DepthSubrectBaseY"u8, 0u);
        block.Set("DLSSNR.DepthSubrectWidth"u8, (uint)depth.Width);
        block.Set("DLSSNR.DepthSubrectHeight"u8, (uint)depth.Height);

        block.Set("DLSSNR.MVecSubrectBaseX"u8, 0u);
        block.Set("DLSSNR.MVecSubrectBaseY"u8, 0u);
        block.Set("DLSSNR.MVecSubrectWidth"u8, (uint)motion.Width);
        block.Set("DLSSNR.MVecSubrectHeight"u8, (uint)motion.Height);

        block.Set("DLSSNR.OutputSubrectBaseX"u8, 0u);
        block.Set("DLSSNR.OutputSubrectBaseY"u8, 0u);
        block.Set("DLSSNR.OutputSubrectWidth"u8, (uint)output.Width);
        block.Set("DLSSNR.OutputSubrectHeight"u8, (uint)output.Height);
    }

    /// <summary>What the network is asked to do to the frame, and what to make of it.</summary>
    private void Strengths(NgxParameters block, in StreamlineFrame frame)
    {
        // Motion is in neural-input pixels. The post-RR pass has already rescaled
        // the vectors into display pixels and removed the projection offset.
        block.Set("Jitter.Offset.X"u8, frame.JitterPixels.X);
        block.Set("Jitter.Offset.Y"u8, frame.JitterPixels.Y);
        block.Set("DLSSNR.JitterOffsetX"u8, frame.JitterPixels.X);
        block.Set("DLSSNR.JitterOffsetY"u8, frame.JitterPixels.Y);
        block.Set("DLSSNR.MVecScaleX"u8, 1f);
        block.Set("DLSSNR.MVecScaleY"u8, 1f);

        // Nought is near and one is far, the ordinary way round, matching the camera.
        block.Set("DLSSNR.DepthInverted"u8, 0);

        block.Set("DLSSNR.Enabled"u8, 1);

        // A frame the history is worthless for: a cut, a new room, a resize — or the first
        // frame after the feature was built, which has no history at all.
        block.Set("DLSSNR.Reset"u8, frame.Reset || _fresh ? 1 : 0);

        block.Set("DLSSNR.Intensity"u8, _uplift.Intensity);
        block.Set("DLSSNR.LocalToneStrength"u8, _uplift.LocalTone);
        block.Set("DLSSNR.GlobalToneStrength"u8, _uplift.GlobalTone);
        block.Set("DLSSNR.LocalStructureStrength"u8, _uplift.LocalStructure);
        block.Set("DLSSNR.SkinStructureStrength"u8, _uplift.SkinStrength);

        block.Set("DLSSNR.UseAutoMask"u8, _uplift.AutoSkinMask ? 1 : 0);
        block.Set("DLSSNR.Style"u8, (uint)_uplift.Style);

        // The interface is drawn after the upscale, over the network's own output, so there
        // is nothing here for it to correct for.
        block.Set("DLSSNR.UICorrection"u8, 0);
    }
}
