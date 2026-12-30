# Keep neural uplift independent from reconstruction and render scale

Status — experimental proposal for Windows x64, D3D12

## Context

The tested neural runtime takes a colour image and guides at a single size.
A 1:1 neural pass need not force the entire engine to render at display
resolution. Super Resolution and Ray Reconstruction already handle scaling.
The two reconstruction paths also have different expectations for jitter.

## Decision

Use the existing quality selector and two independent switches. Without RR,
run neural rendering at render resolution, before ordinary DLSS. With RR,
let RR reconstruct and upscale first. Feed that steady display-size result
to neural rendering with zero additional jitter. Resample depth and motion
at the corresponding jittered source pixel, scaling each motion axis
independently. Convert the light buffer to the network's working range and
back before the existing tone mapper. Keep the HUD outside this pass.

An optional, separately built C++ adapter owns the feature session, creation,
evaluation and release. Streamline keeps its own context. The adapter binds
the selected module's exports and only creates feature 18. The managed code
checks platform, files, exports and runtime results. If the adapter is absent
or the runtime declines, keep the available DLSS path. Check success in the
log because a file being present only makes the setting discoverable.

## Building the adapter for an opt-in test

From the repository root with LLVM-MinGW for x86-64 on PATH, run the
following as a single command. The source has no dependency on vendor headers.

```sh
clang++ -std=c++20 -D_WIN32_WINNT=0x0A00 -O2 -Wall -Wextra -Werror -fno-optimize-sibling-calls -static -shared src/GK3Reborn.Native/NeuralRuntime.cpp -o GK3Reborn.nvngx.dll
```

Place the resulting adapter in `libs/GK3NR/` beside the published application.
The normal runtime search still needs to find `nvngx_dlssnr.dll`. Without a
local override, the adapter tries that module. A separate, optional
`libs/GK3NR/nvngx_dlssnr.dll` selects the exact tested OpenNR FP16 build
(310.9.16). A different local hash declines uplift. The hash identifies
one experimental binary and conveys no vendor approval. Do not replace
any driver or Streamline files. No third-party module is distributed here.

## Consequences

The standard .NET build does not ship the adapter. This is an opt-in
prototype for discussion. Reassess the ABI, runtime provenance, support
policy and packaging before adopting it. A native module is trusted code.
The default build still needs separate validation on machines using only
the vendor runtime. A new build of the FP16 module needs independent review.

Post-RR processing costs more GPU time and memory at high resolutions.
Nearest depth and motion can be inaccurate at occlusion edges. Check motion,
thin silhouettes, HDR highlights and scene changes on other configurations.
A successful frame counter confirms execution, not visual correctness.
