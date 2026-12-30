# Give DLSS Ray Reconstruction its own D3D12 inputs

Status — proposed

## Context

The Streamline DLSSD plugin needs material information and camera transforms
in addition to the four surfaces used for DLSS Super Resolution. Neural uplift
has different files and a different input contract. Recognising one as the
other advertised a feature that could not consume the supplied frame.

## Decision

Detect the two plugins independently. On D3D12, request DLSSD when the pair
of RR libraries is present and the runtime supports reconstruction. Allocate
the extra render targets only for traced geometry using this path. Preserve
the reflection pass's original layout.

Write diffuse albedo, specular albedo and packed world normal / roughness at
the same samples as depth and motion. Pass both view transforms and all seven
surface tags to DLSSD. Use the traced visibility signal before the engine's
temporal shadow filter. RR performs the upscale once. If a guide is missing,
a transform cannot be inverted or evaluation fails, retry ordinary DLSS at
the same quality on the next frame.

## Consequences

Three additional 16-bit RGBA targets use 24 bytes per render pixel while
active. Material guides approximate the engine's mixed baked and traced
lighting. Vulkan has no equivalent
guide-producing mesh path in this change. Runtime detection tests use empty
fixture files. Real feature acceptance is reported separately in the log.
