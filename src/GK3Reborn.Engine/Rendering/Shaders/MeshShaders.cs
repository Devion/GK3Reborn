namespace GK3Reborn.Rendering.Shaders;

/// <summary>
/// The mesh shaders, in GLSL.
/// </summary>
public static class MeshShaders
{
    /// <summary>Declarations both stages share.</summary>
    private const string Common = """
        struct Light
        {
            // xyz position, w the distance at which falloff begins
            vec4 positionAndStart;

            // rgb colour, a the multiplier on it
            vec4 colorAndIntensity;

            // xyz direction for spots, w the distance at which it reaches zero
            vec4 directionAndEnd;

            // cosine of the lit core, cosine of the outer edge, spot flag, emitter radius
            vec4 cone;

            // how far a flame swings, what it settles at, how fast, and its own spread;
            // (0, 1, 0, 0) for every light that stands still
            vec4 flicker;
        };

        layout(set = 0, binding = 0) uniform Frame
        {
            mat4 viewProjection;
            mat4 previousViewProjection;
            vec4 lightDirection;
            vec4 cameraPosition;

            // shadowed lights, occlusion rays, rays per shadow, how much the bake counts
            vec4 rays;

            // occlusion radius, the clock in seconds, and the viewport in pixels
            vec4 tuning;

            // xyz where the light grid starts, w how wide one of its cells is
            vec4 gridOrigin;

            // xyz how many cells along each axis, w how many lights the rig holds
            vec4 gridCounts;

            // xyz the ambient floor, w how much the bake shapes it
            vec4 ambientFloor;

            // xy this frame's jitter in pixels, z how much brighter a self-lit surface is
            // drawn, w unused
            vec4 exposure;

            // The mirror this pass is reflecting about — xyz a unit normal out of the
            // glass, w the offset — and zero in the pass that draws the room as the player
            // sees it. Zero is not a plane: every point is at distance zero from it, so the
            // clip below passes everywhere and the ordinary pass costs no branch.
            vec4 mirrorPlane;
        } frame;

        layout(push_constant) uniform Draw
        {
            mat4 model;
            mat4 previousModel;

            // x selects the lightmap over the rig, y scales the lightmap,
            // z is two flags added together — 1 for a surface that carries its own
            // brightness, 2 for a model standing in the room rather than the room itself —
            // and w is how deep its height map goes in *world* units, zero where it has
            // none. World rather than texture coordinates because the same texture is
            // tiled at wildly different densities across the game — one road texture
            // covers 232 units of street and one lobby floor 32 — and a depth in texture
            // coordinates is seven times deeper on the second for no reason anybody chose.
            vec4 shading;

            // The surface's finish where no map says otherwise: x roughness, y metalness,
            // z specular reflectance at normal incidence, w how much of the normal map to
            // believe. A map multiplies the first two rather than replacing them.
            vec4 material;

            // How this batch moves in the wind: x how far, as a fraction of the model's own
            // height, y how fast, and z the clock as it stood a frame ago. Zero for
            // everything that is not foliage, which is almost everything.
            //
            // The old clock is here rather than in the frame block because it is only ever
            // wanted beside the other two: it is what lets a swaying leaf report its own
            // movement to the temporal filter instead of reporting none, and a leaf that
            // claims to have been still is a leaf the filter smears.
            //
            // w is a lodger and unrelated to the other three: how much of a mirror's
            // texture is drawn frame rather than glass. GK3's mirrors carry their ornate
            // silver frames in the texture, so the reflection has to stop short of the
            // edge. It rides here because the block has no other free slot and the two
            // sets have nothing in common — a mirror does not sway, and a leaf's w is zero.
            vec4 wind;

            // Which shell of a coat this draw is: x how far up the fur it stands, zero at
            // the skin and one at the tips, y how deep the whole coat is in world units,
            // z how many strands cross one turn of the texture. All zero for everything
            // that is not an animal, and `y` above zero is what says a surface has fur at
            // all — so the shading below can darken the skin under a coat without also
            // darkening every surface in the game.
            vec4 fur;

            // Where the lit glass of a CRT is inside this surface's texture: xy one corner,
            // zw the other. A rectangle with no area — which is what all zero is — for
            // everything that is not a screen, and that is everything but one monitor.
            //
            // A rectangle rather than an inset, unlike the mirror's, because a monitor's
            // glass is not centred in its case: the picture sits 0.141 down from the top and
            // 0.156 up from the bottom, and the case's brow is the difference.
            vec4 screen;
        } draw;
        """;

    private const string Vertex = """
        layout(location = 0) in vec3 inPosition;
        layout(location = 1) in vec3 inNormal;
        layout(location = 2) in vec2 inTexCoord;
        layout(location = 3) in vec2 inLightmapCoord;

        // The same vertex a pose ago. A rigid batch binds the same buffer to both streams,
        // so this is its own position and the motion comes out as the transform's alone.
        layout(location = 4) in vec3 inPreviousPosition;

        layout(location = 0) out vec3 outNormal;
        layout(location = 1) out vec2 outTexCoord;
        layout(location = 2) out vec2 outLightmapCoord;
        layout(location = 3) out vec3 outWorld;

        // Where this vertex is now and where it was, both in clip space. The fragment
        // stage divides them and takes the difference, which it cannot do from an
        // interpolated screen position: perspective division does not survive
        // interpolation, so the two clip positions have to travel and be divided there.
        layout(location = 4) out vec4 outPreviousClip;

        // Where a leaf has drifted to, in the model's own space.
        //
        // Two things make this cheap enough to do on every vertex of a wood. The sway is
        // applied *before* the model transform, so it is in units of the tree's own height
        // and a grown tree — base at the origin, exactly one unit tall — needs no constant
        // of its own to be moved by the right amount whether it is forty units high or four
        // hundred. And the phase comes from where the tree stands, which the transform
        // already carries, so a stand of forty trees does not beat in time.
        //
        // Two waves rather than one, at frequencies that do not divide into each other, so
        // a crown breathes rather than metronomes. The lower a leaf hangs the less it
        // travels, which is what makes the movement read as a tree bending rather than as a
        // texture sliding.
        vec3 Sway(vec3 position, float seconds)
        {
            if (draw.wind.x == 0.0)
            {
                return position;
            }

            // Grass, which is thousands of clumps baked into one mesh in world space and so
            // has no model height to bend as a fraction of. A blade bends from its root by
            // how far up the blade the vertex is — which its texture coordinate says, the
            // root at the bottom of the card — by a fixed distance at the tip, and its
            // phase comes from where it stands, so a gust runs across a field rather than
            // the whole field nodding together.
            if (draw.wind.x < 0.0)
            {
                float up = clamp(1.0 - inTexCoord.y, 0.0, 1.0);
                float bend = -draw.wind.x * up * up;
                float where = dot(position.xz, vec2(0.011, 0.007));
                float gust = (seconds * draw.wind.y) + where;

                return position + vec3(
                    (sin(gust) + (0.4 * sin((gust * 2.3) + 1.0))) * bend,
                    -abs(sin(gust)) * bend * 0.25,
                    (cos((gust * 0.9) + 0.6) + (0.3 * cos(gust * 2.9))) * bend * 0.7);
            }

            float held = clamp(position.y, 0.0, 1.0);
            float reach = draw.wind.x * held * held;
            float phase = dot(draw.model[3].xyz, vec3(0.021, 0.017, 0.013));
            float at = (seconds * draw.wind.y) + phase;

            return position + vec3(
                (sin(at) + (0.35 * sin(at * 2.7))) * reach,
                sin(at * 1.9) * reach * 0.18,
                (cos(at * 0.83) + (0.30 * cos(at * 2.3))) * reach * 0.7);
        }

        // A shell of fur stands off the skin along the vertex's own normal.
        //
        // Before the model transform, like the sway above, so the offset is in the model's
        // own units. GK3 places its models with a rotation and a translation and no scale,
        // so that is the same length in the world — and where a placement ever does scale,
        // scaled fur on a scaled animal is the right answer anyway.
        //
        // The normal is the one the model was authored with. A character animates by having
        // its vertex positions rewritten with its normals left where they were, so on a
        // moving limb the coat leans by however much that limb has turned. It is the same
        // stale normal everything else on the model is already lit by, and it is why the
        // depth is capped: the error is proportional to it.
        vec3 Shell(vec3 position, vec3 normal)
        {
            return draw.fur.x <= 0.0
                ? position
                : position + (normal * draw.fur.x * draw.fur.y);
        }

        void main()
        {
            vec4 world = draw.model * vec4(Shell(Sway(inPosition, frame.tuning.y), inNormal), 1.0);
            vec4 clip = frame.viewProjection * world;

            gl_Position = clip;
            outNormal = normalize(mat3(draw.model) * inNormal);
            outTexCoord = inTexCoord;
            outLightmapCoord = inLightmapCoord;
            outWorld = world.xyz;

            outPreviousClip =
                frame.previousViewProjection *
                (draw.previousModel *
                    vec4(Shell(Sway(inPreviousPosition, draw.wind.z), inNormal), 1.0));
        }
        """;

    private const string Fragment = """
        layout(location = 0) in vec3 inNormal;
        layout(location = 1) in vec2 inTexCoord;
        layout(location = 2) in vec2 inLightmapCoord;
        layout(location = 3) in vec3 inWorld;
        layout(location = 4) in vec4 inPreviousClip;

        layout(location = 0) out vec4 outColor;

        // The surface, and how far it moved. Nothing in the picture uses either; they are
        // what lets anything filter over time.
        layout(location = 1) out vec4 outNormalTarget;
        layout(location = 2) out vec2 outMotion;

        #ifdef RAY_TRACING
        // The rig's light with nothing in the way. Kept apart from the rest so the
        // denoised shadow can multiply it after the geometry is gone; a fragment shader
        // cannot wait for a filter that has not run yet.
        layout(location = 3) out vec4 outDirect;
        #endif

        #ifdef DLSS_RR_GUIDES
        layout(location = 4) out vec4 rrDiffuse;
        layout(location = 5) out vec4 rrSpecular;
        layout(location = 6) out vec4 rrNormalRoughness;
        #endif

        // The rig, and which of it reaches where.
        //
        // Storage buffers rather than uniform blocks, and that is the whole of why there is
        // no longer a limit of sixty-four lights on a scene: a uniform block has to be
        // sized at compile time and the standard guarantees only 16 KB of one. A storage
        // buffer is unsized on both sides.
        //
        // What made the limit bearable before was truncating the rig to its brightest few,
        // which is the wrong failure — it drops the lamp beside the player because a
        // streetlight three rooms away is brighter. Now nothing iterates the whole rig: a
        // fragment reads the cell it stands in and loops the handful of lights that
        // actually reach it. See SceneLightGrid.
        layout(std430, set = 0, binding = 1) readonly buffer Rig
        {
            // x is how many of the array are in use
            vec4 counts;
            Light lights[];
        } rig;

        layout(std430, set = 0, binding = 2) readonly buffer Cells
        {
            // Where each cell's list starts, with one more on the end for the last cell.
            int at[];
        } cells;

        layout(std430, set = 0, binding = 3) readonly buffer Reaching
        {
            int lights[];
        } reaching;

        #ifdef RAY_TRACING
        layout(set = 0, binding = 4) uniform accelerationStructureEXT scene;
        #endif

        // The room as the mirror sees it, rendered a moment ago from the camera reflected
        // through the mirror's plane, at exactly the size of this frame.
        //
        // <b>It is sampled by screen position and by nothing else.</b> Reflection fixes the
        // mirror's plane pointwise, so a point on the glass has the same clip position under
        // the mirrored view matrix as under the real one and therefore lands on the same
        // pixel in both renders. That is the whole of the mapping: no matrix, no second set
        // of texture coordinates, and nothing per-mirror in this shader beyond the flag and
        // the inset.
        //
        // Set 0 rather than set 1 because there is one of these for the frame and not one
        // for each surface. Its binding number is above the acceleration structure's while
        // sitting below it in the layout array, so that the count can still leave the
        // structure off on a device that cannot trace; see MeshPipeline.
        layout(set = 0, binding = 5) uniform sampler2D mirrorReflection;

        layout(set = 1, binding = 0) uniform sampler2D baseColor;
        layout(set = 1, binding = 1) uniform sampler2D lightmapTexture;
        layout(set = 1, binding = 2) uniform sampler2D normalTexture;

        // Occlusion in red, roughness in green, metalness in blue: the glTF packing. A
        // surface with no map binds a neutral one — unoccluded, fully rough, not a metal —
        // which multiplies out to the surface the renderer drew before any of this existed.
        layout(set = 1, binding = 3) uniform sampler2D ormTexture;

        // Mid grey is the modelled surface. Only read where the height scale is non-zero,
        // which it is only for a surface that actually has a map.
        layout(set = 1, binding = 4) uniform sampler2D heightTexture;

        // How much of the ambient floor survives where the bake says a surface is in
        // shadow, and how hard the bake's own brightness lifts it where it is not. The floor
        // is not nought: a corner the artists left black still has to read as a corner rather
        // than as a hole, and traced occlusion is what darkens it properly.
        const float kHintFloor = 0.30;
        const float kHintScale = 3.0;

        // A GK3 unit is roughly two and a half centimetres — a character stands about
        // seventy tall — so this offsets a ray start by under two centimetres. Enough to
        // clear the surface it came from without floating visibly above it.
        const float kRayBias = 0.75;

        // And this lifts the start off the surface along its normal, which is a different
        // thing and the one that matters. A minimum distance is measured *along the ray*,
        // so a ray leaving at a grazing angle — which is every ray on a curved surface
        // facing away from the light — is still within a hair of the surface after it and
        // hits the surface it started on. On a wall there are few such angles; on a face
        // there is little else, which is why the room was clean and Gabriel was covered in
        // black speckle.
        //
        // Two and a half units, about six centimetres. It has to clear not only the
        // surface but the gap between the smooth normal a low-polygon character is shaded
        // with and the flat triangle the ray actually starts on, which on a face is most
        // of the error.
        const float kNormalBias = 6.0;

        // One number in [0,1) per cell of the strand grid. Not a good hash by any standard
        // — it is the sine-fract one everybody uses — but it is asked the same question
        // about the same cell every frame, and being *stable* is the whole requirement.
        // An unstable one would make the coat crawl.
        float StrandNoise(vec2 cell)
        {
            return fract(sin(dot(cell, vec2(127.1, 311.7))) * 43758.5453);
        }

        // Which way the coat is combed, in texture space.
        //
        // Every hair leans the same way with a little of its own on top. Fur has a nap, and
        // the two alternatives both fail in the same picture: leaning every hair at random
        // is a thistle, and leaning none of them is a hedgehog — because at a silhouette,
        // which is where nearly all of an animal this size is read, a hair standing along
        // the normal points straight at the viewer's eye and draws as a spine.
        const vec2 kComb = vec2(0.62, 0.28);

        // Whether this shell still has fur here.
        //
        // The strands are a grid in texture space and never geometry: each cell holds one
        // hair, and a shell keeps a hair only while it is still that tall. Short hairs drop
        // away in the first shell or two and the few tall ones carry the fringe, so a
        // silhouette that would otherwise be twelve concentric outlines of the same animal
        // comes out ragged — which is the whole point of doing this rather than correcting
        // a roughness.
        //
        // **Nine cells, not one.** A hair that leans far enough to leave its own cell has
        // to be found from the cell it leans *into*, or it does not draw at all: the first
        // version tested only the cell under the fragment, so every hair that leaned more
        // than half a cell simply vanished over the top half of its length. What survived
        // was the hairs that happened to lean least — the straight ones, standing along the
        // normal — which is exactly the set that reads as spines.
        bool InStrand(vec2 uv, float height)
        {
            vec2 cell = uv * draw.fur.z;
            vec2 base = floor(cell);
            vec2 within = fract(cell);

            for (int y = -1; y <= 1; y++)
            {
                for (int x = -1; x <= 1; x++)
                {
                    vec2 id = base + vec2(x, y);

                    // Most hairs are short. Squaring the hash puts two thirds of the coat
                    // in the inner half of it, which is what a coat is; spread evenly, two
                    // thirds of the hairs reach the outermost shells and every one of them
                    // is a needle a pixel wide against a lit wall.
                    float chance = StrandNoise(id);
                    float tall = 0.18 + (0.82 * chance * chance);

                    if (height > tall)
                    {
                        continue;
                    }

                    float rise = height / tall;

                    // Where it is rooted, and where the lean has carried it by this height.
                    // The lean grows with the square of the rise: a hair bending under its
                    // own weight rather than a straight bristle tipped over.
                    vec2 root = (vec2(StrandNoise(id + 17.0), StrandNoise(id + 91.0)) - 0.5) * 0.3;
                    vec2 lean = kComb +
                        ((vec2(StrandNoise(id + 41.0), StrandNoise(id + 73.0)) - 0.5) * 0.7);

                    vec2 at = vec2(x, y) + 0.5 + root + (lean * rise * rise);

                    // Fat at the root and gone at the tip. Squared, because a taper that
                    // falls off linearly spends most of a hair's length one texel wide,
                    // and one texel wide is the width at which a hair stops being hair and
                    // becomes a hard black dot with nothing to blend it into its neighbour.
                    float taper = 1.0 - rise;

                    if (distance(within, at) <= (0.55 * taper * taper))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Where a ray should start: off the surface, along its normal.
        vec3 RayStart(vec3 position, vec3 normal)
        {
            return position + (normal * kNormalBias);
        }

        // How much a light has to contribute before its shadow is worth a ray. Below this
        // the shadow it casts is under a step of an eight-bit channel, so tracing it costs
        // a ray and changes no pixel.
        const float kShadowFloor = 0.004;

        // The reciprocal of the golden ratio. Advancing an angle by this fraction of a
        // turn spaces successive samples about as evenly as a sequence can.
        const float kGolden = 0.6180339887;

        // A random value for this pixel, taken from the pixel rather than from the point
        // it shades: world coordinates run into the hundreds, and a sine of a number that
        // large loses enough precision to band into visible patterns across a wall.
        //
        // And from the pixel *only* — the frame number used to go in here as well. Varying
        // the seed each frame is what lets a temporal filter average the noise away, and
        // there is no temporal filter: the grain simply changed every frame, which reads as
        // a pattern crawling across the picture and is far more distracting than grain that
        // sits still. One frame to the next, 15% of the picture used to move by more than a
        // step of an eight-bit channel with nothing in the room moving at all.
        //
        // Fixed to the pixel, the noise becomes a dither pattern locked to the screen. That
        // is the right trade until something accumulates frames, and it is why High showed
        // this worse than Medium: High leans less on the bake, so more of what you see comes
        // from the sampled terms.
        float PixelNoise(float salt)
        {
            vec3 seed = vec3(gl_FragCoord.xy, salt);

            return fract(sin(dot(seed, vec3(12.9898, 78.233, 37.719))) * 43758.5453);
        }

        void Basis(vec3 normal, out vec3 tangent, out vec3 bitangent)
        {
            // Frisvad's method, with the branch that avoids its singularity at the pole.
            vec3 up = abs(normal.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);

            tangent = normalize(cross(up, normal));
            bitangent = cross(normal, tangent);
        }

        #ifdef RAY_TRACING
        bool Occluded(vec3 origin, vec3 direction, float reach)
        {
            rayQueryEXT query;

            rayQueryInitializeEXT(
                query,
                scene,
                gl_RayFlagsTerminateOnFirstHitEXT | gl_RayFlagsOpaqueEXT,
                0xFF,
                origin,
                kRayBias,
                direction,
                reach);

            while (rayQueryProceedEXT(query)) { }

            return rayQueryGetIntersectionTypeEXT(query, true) !=
                   gl_RayQueryCommittedIntersectionNoneEXT;
        }

        // How much of a light reaches a point: one ray for a hard shadow, several jittered
        // across the emitter's own radius for a soft one.
        float Unblocked(
            vec3 position, vec3 normal, Light light, vec3 toLight, float distance, int samples)
        {
            vec3 start = RayStart(position, normal);

            if (samples <= 1)
            {
                return Occluded(start, toLight / distance, distance) ? 0.0 : 1.0;
            }

            vec3 tangent;
            vec3 bitangent;
            Basis(toLight / distance, tangent, bitangent);

            float radius = light.cone.w;
            float jitter = PixelNoise(3.0);
            float turn = PixelNoise(4.0);
            float visible = 0.0;

            for (int i = 0; i < samples; i++)
            {
                float angle = 6.2831853 * fract(turn + (float(i) * kGolden));
                float offset = radius * sqrt((float(i) + jitter) / float(samples));

                vec3 target = toLight +
                              (tangent * cos(angle) * offset) +
                              (bitangent * sin(angle) * offset);

                float reach = length(target);
                visible += Occluded(start, target / reach, reach) ? 0.0 : 1.0;
            }

            return visible / float(samples);
        }

        float Occlusion(vec3 position, vec3 normal, int samples, float radius)
        {
            vec3 start = RayStart(position, normal);
            vec3 tangent;
            vec3 bitangent;
            Basis(normal, tangent, bitangent);

            // Stratified rather than drawn independently: the elevation steps once
            // through the hemisphere and the azimuth advances by the golden angle, so
            // eight rays cover the hemisphere evenly instead of clumping and leaving
            // gaps. At this sample count that is most of the difference between a smooth
            // occlusion term and the grain the same eight rays used to produce.
            float jitter = PixelNoise(1.0);
            float turn = PixelNoise(2.0);
            float open = 0.0;

            for (int i = 0; i < samples; i++)
            {
                // Cosine-weighted, so the samples cluster where they matter most.
                float u = (float(i) + jitter) / float(samples);
                float radial = sqrt(u);
                float angle = 6.2831853 * fract(turn + (float(i) * kGolden));

                vec3 direction = normalize(
                    (tangent * radial * cos(angle)) +
                    (bitangent * radial * sin(angle)) +
                    (normal * sqrt(max(0.0, 1.0 - u))));

                open += Occluded(start, direction, radius) ? 0.0 : 1.0;
            }

            return open / float(samples);
        }
        #endif

        // What this surface is made of, at this pixel. Filled once per fragment and passed
        // around rather than re-sampled, because the ORM texture is read in three places.
        struct Surface
        {
            vec3 albedo;
            vec3 f0;
            float roughness;
            float metalness;
            float occlusion;

            // Whether this surface has a measured finish to shade with: one where a
            // generated ORM map is bound, zero everywhere else. It scales the whole
            // specular term and the energy the diffuse gives up to it, so zero is exactly
            // Lambert rather than nearly Lambert. See Shade.
            float sheen;
        };

        // GGX, the microfacet distribution everything modern uses. The specular highlight's
        // shape: narrow and bright on something smooth, broad and dim on something rough.
        // Whether a texture coordinate lands on a mirror's glass rather than on the frame
        // drawn around it. GK3's mirrors are not cards of pure reflection: MIRRORLEFT1,
        // MIRRORRIGHT1 and TE4MIRROR all carry the ornate silver frame in the texture, in a
        // border about a twelfth of the way in, and reflecting the whole card paints it out.
        //
        // The coordinate is wrapped first. A mirror is drawn once over its own card, but
        // GK3 stores v running from -1 to 0 rather than 0 to 1 across most of the corpus,
        // and an unwrapped test against an inset calls the whole surface frame.
        bool InsideGlass(vec2 coord, float inset)
        {
            if (inset <= 0.0)
            {
                return true;
            }

            vec2 within = fract(coord);

            return all(greaterThan(within, vec2(inset))) &&
                   all(lessThan(within, vec2(1.0 - inset)));
        }

        // How many scanlines the raster is drawn at, down the glass.
        //
        // A number about the monitor and not about the texture. GK3 paints Larry's screen at
        // 128 texels and the enhanced pack at 2048, and the machine is the same machine
        // either way: a nine-inch monochrome terminal, which is a few hundred lines.
        const float ScreenLines = 240.0;

        // How many pixels one of those lines is never allowed to be thinner than.
        //
        // <b>The raster is drawn at whichever is coarser, its own pitch or this.</b> Seen
        // through Larry's window the whole glass is a couple of hundred pixels tall, and 240
        // lines into 200 pixels is not a raster: it is a moiré that crawls whenever the
        // camera moves and that a temporal filter will smear across the room. Fading the
        // contrast out instead was the first attempt, and it is worse — the honest answer is
        // that the screen is too far away to resolve a raster, and the effect that says a
        // computer is on then shows nothing at all at every distance the game ever draws it.
        //
        // So the lines coarsen with distance rather than disappearing, which is also what
        // one actually looks like across a room: the pitch is not what an eye picks out at
        // ten feet, the *fact of a raster* is.
        const float ScreenLineFloor = 2.5;

        // How dark the gaps between them are. Past about a half the screen reads as a
        // venetian blind rather than as a phosphor raster, because the lines stop being the
        // texture between the beams and start being the picture.
        const float ScreenLineDepth = 0.32;

        // How long the refresh bar takes to cross the glass, in seconds, and how broad it is
        // as a share of the glass — a standard deviation rather than an edge, because a
        // refresh has no edge.
        //
        // Slower and wider than a real one, and deliberately: a CRT refreshes sixty times a
        // second, which at sixty frames a second is a bar that never appears to move — and
        // at any other frame rate is a bar that beats against it. What is drawn here is what
        // a camera sees rather than what an eye does, because what a camera sees is the
        // thing everybody recognises as a screen that is switched on.
        const float ScreenSweep = 2.6;
        const float ScreenBar = 0.085;

        // How much brighter the phosphor is under the bar, and how much of the screen's own
        // colour the bar puts on the black between the letters.
        const float ScreenLift = 0.30;
        const float ScreenGlow = 0.55;

        // A lit CRT, drawn over the glass of a monitor and nowhere else.
        //
        // GK3 makes a computer look switched on the only way its engine could: five pictures
        // of the same screen with a row more amber text on each, cycled three times a second
        // by an animation. What a phosphor raster actually is — lines, a refresh crossing
        // them, and the whole picture breathing — is arithmetic, so this draws it, and the
        // texture goes back to being one picture of one screen.
        //
        // <b>The rectangle is the whole of what makes it safe.</b> The texture is a picture
        // of a monitor and not of a screen: the beige case is in it, and scanlines over a
        // beige case are not a computer, they are a fault. A screen with no measured glass
        // is not treated as a screen at all; see SurfaceFinish.Lit.
        vec3 Raster(vec3 phosphor, vec2 coord, float seconds)
        {
            // A rectangle with no area: not a screen. This is every surface in the game but
            // one, so it is the first line and it is a comparison rather than a texture read.
            if (draw.screen.z <= draw.screen.x || draw.screen.w <= draw.screen.y)
            {
                return phosphor;
            }

            // Wrapped, for the same reason InsideGlass wraps: GK3 stores v running from -1
            // to 0 across most of the corpus, and Larry's monitor is one of them. Unwrapped,
            // every fragment of it is outside the rectangle and the screen never lights.
            vec2 span = draw.screen.zw - draw.screen.xy;
            vec2 glass = (fract(coord) - draw.screen.xy) / span;

            if (any(lessThan(glass, vec2(0.0))) || any(greaterThan(glass, vec2(1.0))))
            {
                return phosphor;
            }

            // Scanlines, at the coarser of the monitor's own pitch and what this many
            // pixels of screen can hold.
            //
            // Measured on the unwrapped coordinate. fract has a step in it, and a derivative
            // taken across that step is the width of the whole texture rather than of a
            // pixel — which would put a bright seam along one edge of the monitor.
            float pixels = span.y / max(fwidth(coord.y), 1e-7);
            float lines = min(ScreenLines, pixels / ScreenLineFloor);
            float line = 0.5 - (0.5 * cos(6.2831853 * glass.y * lines));
            float raster = mix(1.0 - ScreenLineDepth, 1.0, line);

            // The refresh bar, wrapped so that it leaves the bottom of the glass and arrives
            // at the top in the same instant rather than jumping back.
            float sweep = fract((seconds / ScreenSweep) - glass.y);
            float away = min(sweep, 1.0 - sweep);
            float bar = exp(-(away * away) / (2.0 * ScreenBar * ScreenBar));

            // What colour the screen is, read from the middle of its own glass at a level
            // coarse enough to be the phosphor rather than one texel of one letter. It is
            // what gives the bar something to lift on the black between the lines, and it is
            // measured rather than chosen: a screen the artists painted amber gets an amber
            // bar without anybody writing the word amber down.
            vec3 glow = textureLod(baseColor, mix(draw.screen.xy, draw.screen.zw, vec2(0.5)), 5.0).rgb;

            // And a slow, irregular breath over all of it. Two waves whose periods do not
            // divide into each other, so it wanders instead of pulsing; a screen that pulses
            // on the beat reads as a lamp with a loose contact rather than as a computer.
            float breath = 1.0 + (0.015 * sin(seconds * 11.0) * sin(seconds * 3.1));

            return (phosphor * raster * (breath + (bar * ScreenLift))) +
                   (glow * bar * ScreenGlow);
        }

        // How far apart the two samplings of a ground texture are, and how much of the
        // second is mixed in. The second is the same picture stretched four times over, so
        // its period and the first's do not divide into one another and the pair has no
        // period a viewer can find. The offset is there so that the two are never the same
        // texels: without it the mix is the texture itself wherever the scales cross.
        //
        // Proven in the reconstructed horizon's own shader first, where one sampling of a
        // tile across a kilometre of hillside was plainly one tile. See TerrainShaders.
        const float kGroundSecondScale = 0.23;
        const float kGroundSecondMix = 0.45;
        const vec2 kGroundSecondOffset = vec2(7.31, 3.7);

        // And how far away it has to be to get all of that. A repeat is three to nine
        // metres of ground, so underfoot a viewer sees one tile and there is no repetition
        // to hide — only detail to lose. Mixed at a fifth in the first seven metres and in
        // full past thirty-five, which is where a second copy of the same tile first
        // appears in the same glance.
        const float kGroundNear = 300.0;
        const float kGroundFar = 1450.0;
        const float kGroundNearMix = 0.2;

        // The two wavelengths the ground is shaded over, in GK3 units — a unit is about two
        // and a half centimetres, so these are roughly twenty metres and six. Both well
        // above one repeat of the texture, which is three to nine metres: a variation
        // finer than the thing it is varying only sharpens what it was meant to hide.
        const float kGroundBroad = 830.0;
        const float kGroundFine = 250.0;

        // How much lighter or darker each of those may make the ground. Small numbers: this
        // is a field drying unevenly, not a spotlight.
        const float kGroundBroadShade = 0.14;
        const float kGroundFineShade = 0.07;

        // Where ground stops being flat enough to be soil. The rise of the surface normal,
        // so 0.93 is about twenty-one degrees and 0.72 about forty-four.
        const float kGroundStandsUp = 0.93;
        const float kGroundFallsAway = 0.72;

        // What a steep face gets: its colour pulled towards its own grey, since bare rock
        // under thin soil is the same stuff with the green gone out of it, and a rougher
        // finish because it is broken rather than laid.
        const float kGroundBared = 0.35;
        const float kGroundBaredRougher = 0.12;

        // One number in [0,1) per cell of a grid, smoothed across it.
        //
        // The hash is StrandNoise's, which is the sine-fract one everybody uses. Poor by
        // any standard and sufficient for the same reason it is sufficient there: it is
        // asked the same question about the same cell every frame, and a ground that
        // shimmered would be worse than a ground that repeats.
        float GroundNoise(vec2 at)
        {
            vec2 cell = floor(at);
            vec2 into = fract(at);

            // Smoothstep between cells rather than a straight lerp: a linear interpolation
            // of a value noise leaves a crease along every cell boundary, and a crease
            // every twenty metres across a hillside is a grid again.
            into = into * into * (3.0 - (2.0 * into));

            return mix(
                mix(StrandNoise(cell), StrandNoise(cell + vec2(1.0, 0.0)), into.x),
                mix(StrandNoise(cell + vec2(0.0, 1.0)), StrandNoise(cell + vec2(1.0, 1.0)), into.x),
                into.y);
        }

        // The ground of a room out of doors, and what keeps it from reading as one bitmap
        // laid a thousand times.
        //
        // Three things, and every one of them decided in world space rather than in the
        // texture's: the ground of an outdoor room is thirty to four hundred surfaces, each
        // with texture coordinates of its own, and anything driven by those has a seam
        // along every join between them. World space has no seams by construction.
        //
        // What this does not do is recover the ramp. SOLIDDIRT, 1QTR_GRASS, HALF_GRASS,
        // 3QTR_GRASS and SOLIDGRASS are five pre-mixed steps of one blend that the artists
        // chose between per triangle, so the ground's own variation has five levels and
        // every change of level lands on a triangle edge. Blending those continuously needs
        // the next step's picture bound beside this one, which is a sixth texture in the
        // material and a change to both backends; it is not here.
        vec3 Ground(vec3 colour, vec2 coord, float varies, inout float roughness)
        {
            // The same picture at a second scale, mixed in. Nothing is offset in the
            // texture's own space and no derivative is touched, so whatever the march
            // worked out about this fragment still holds: the second sampling adds colour
            // and takes nothing away from the relief.
            vec3 second = texture(
                baseColor, (coord * kGroundSecondScale) + kGroundSecondOffset).rgb;

            float away = smoothstep(
                kGroundNear, kGroundFar, distance(frame.cameraPosition.xyz, inWorld));

            vec3 broken = mix(
                colour,
                second,
                mix(kGroundNearMix, 1.0, away) * kGroundSecondMix * varies);

            // Two octaves of low-frequency shade. Centred on nought so that a room's mean
            // exposure is exactly what the artists lit: this moves ground about, it does
            // not lift or drop it.
            vec2 at = inWorld.xz;

            float broad = GroundNoise(at / kGroundBroad) - 0.5;
            float fine = GroundNoise((at / kGroundFine) + vec2(31.7, 11.3)) - 0.5;

            float shade = 1.0 +
                (varies * 2.0 *
                    ((broad * kGroundBroadShade) + (fine * kGroundFineShade)));

            broken *= shade;

            // And what lies steep is barer. Measured off the geometric normal, which after
            // the relief pass is the ground's own shape rather than the plane it was
            // authored on — so the sides of a cut gully bare themselves and its floor does
            // not.
            float rise = abs(normalize(inNormal).y);
            float bared =
                varies * (1.0 - smoothstep(kGroundFallsAway, kGroundStandsUp, rise));

            if (bared > 0.0)
            {
                // Towards its own luminance rather than towards a colour written here. A
                // rock face in Rennes-le-Chateau is limestone and one at Coume Sourde is
                // white, and neither of them is a number this shader could know.
                float grey = dot(broken, vec3(0.2126, 0.7152, 0.0722));

                broken = mix(broken, vec3(grey), bared * kGroundBared);
                roughness = clamp(
                    roughness + (bared * kGroundBaredRougher), 0.03, 1.0);
            }

            return broken;
        }

        float Distribution(float nDotH, float roughness)
        {
            // Squared once for perceptual roughness, which is what an artist and a texture
            // both mean by the word, and again for the distribution itself.
            float a = roughness * roughness;
            float aa = a * a;
            float d = (nDotH * nDotH * (aa - 1.0)) + 1.0;

            return aa / max(3.14159265 * d * d, 1e-7);
        }

        // Smith's height-correlated visibility term, which is the geometric shadowing and
        // the BRDF's denominator folded together. Written this way because the two cancel
        // partially, and multiplying them out separately loses precision where it is least
        // affordable: at grazing angles, which is where a specular term is most visible.
        float Visibility(float nDotV, float nDotL, float roughness)
        {
            float a = roughness * roughness;
            float aa = a * a;

            float v = nDotL * sqrt((nDotV * nDotV * (1.0 - aa)) + aa);
            float l = nDotV * sqrt((nDotL * nDotL * (1.0 - aa)) + aa);

            return 0.5 / max(v + l, 1e-7);
        }

        // Schlick's approximation to Fresnel: how much more a surface reflects the further
        // from head-on it is looked at. It is what makes a matte floor go bright at the far
        // end of a corridor, and it applies to metals and dielectrics alike.
        vec3 Fresnel(float vDotH, vec3 f0)
        {
            float f = pow(clamp(1.0 - vDotH, 0.0, 1.0), 5.0);

            return f0 + ((vec3(1.0) - f0) * f);
        }

        // One light's contribution: Lambert diffuse plus a Cook-Torrance specular lobe.
        //
        // A metal has no diffuse term at all — it has no subsurface for light to scatter
        // out of — and tints its reflection with its own base colour, which is why metalness
        // is a switch between two shading models rather than a slider between two numbers.
        // A classifier that calls a stone wall metal produces a picture nobody could mistake
        // for correct, which is the argument for reporting the count.
        // How rough a surface has to behave for a light that is not a point.
        //
        // The rig's lamps have a radius — a bulb, a shade, a window — and treating one as a
        // point puts a pinpoint mirror highlight on anything smooth, because all of its
        // energy is arriving from a single direction that it never really arrives from. The
        // standard correction widens the microfacet lobe by the light's apparent size and
        // renormalises so the total energy is unchanged: a lamp a foot across seen from
        // across a room is still nearly a point, and the same lamp a hand's width away is
        // a soft sheen rather than a star.
        //
        // Without it, GK3's hair — 0.44 in its generated map, which is a perfectly
        // reasonable number for hair — came out as a bright plastic sweep across the crown
        // under a lobby's forty-one lamps.
        float Widened(float roughness, float radius, float distance, out float energy)
        {
            float alpha = roughness * roughness;
            float widened = clamp(alpha + (radius / max(2.0 * distance, 1e-4)), alpha, 1.0);

            // Energy in the lobe is proportional to the square of its width, so a lobe made
            // wider has to be made proportionally dimmer or a big lamp brightens the room
            // by being big.
            float ratio = alpha / max(widened, 1e-4);
            energy = ratio * ratio;

            return sqrt(widened);
        }

        vec3 Shade(
            Surface surface, vec3 normal, vec3 toEye, vec3 toLight,
            float radius, float distance)
        {
            float nDotL = max(dot(normal, toLight), 0.0);

            if (nDotL <= 0.0)
            {
                return vec3(0.0);
            }

            // Not "half": GLSL reserves the word.
            vec3 halfway = normalize(toLight + toEye);
            float nDotV = max(dot(normal, toEye), 1e-4);
            float nDotH = max(dot(normal, halfway), 0.0);
            float vDotH = max(dot(toEye, halfway), 0.0);

            float energy;
            float roughness = Widened(surface.roughness, radius, distance, energy);

            vec3 fresnel = Fresnel(vDotH, surface.f0) * surface.sheen;

            // Times pi, and the pi is not decoration.
            //
            // A textbook BRDF divides the diffuse by pi and leaves the light's radiance
            // alone. This rig's intensities were authored in 3ds Max in 1999 and tuned
            // here against a plain Lambert with no pi anywhere, so introducing the division
            // darkened every rig-lit surface to a third of what it was while leaving the
            // specular at full strength. Multiplying both terms by pi instead is the same
            // BRDF with the light's radiance scaled by pi, which is the convention the
            // authored numbers are already in — and it leaves the lightmapped and ambient
            // paths untouched.
            vec3 specular = fresnel *
                Distribution(nDotH, roughness) *
                Visibility(nDotV, nDotL, roughness) * 3.14159265 * energy;

            // Energy that was not reflected is what is left for the diffuse term, and a
            // metal keeps none of it.
            //
            // The sheen is inside the Fresnel rather than only on the specular, and that is
            // the whole of it: Schlick's approximation returns *one* at grazing incidence
            // whatever f0 is, so switching the lobe off by zeroing the reflectance leaves a
            // hard white rim around every silhouette and takes the diffuse away underneath
            // it. Gabriel came out looking like a mannequin lit from behind, which is a
            // very good description of a rim light with nothing else.
            vec3 diffuse = (vec3(1.0) - fresnel) * (1.0 - surface.metalness) * surface.albedo;

            return (diffuse + specular) * nDotL;
        }

        // Where a flame's light stands at this instant, as a multiplier on its intensity.
        //
        // Four sines whose rates share no common multiple, so the sum does not repeat
        // inside any time anybody stands in the room and reads as a fire rather than as a
        // pulse. Their amplitudes total one, which is what holds the swing to exactly what
        // the light asked for.
        //
        // **It is the light's bias at t = 0**, because every term is a sine of a phase that
        // starts at nought. So a still frame rendered at the start of the clock is the
        // picture this renderer has always drawn: one for a light the artists placed, and
        // nought for a light synthesized for a fire they left dark, which then contributes
        // nothing at all. Two flames are told apart by *rate* rather than by phase for that
        // reason — an offset in the phase would move the first frame, and comparing frames
        // is how everything in this project is checked.
        float Flicker(Light light)
        {
            if (light.flicker.x <= 0.0)
            {
                return light.flicker.y;
            }

            float t = frame.tuning.y * light.flicker.z *
                      (0.75 + (0.5 * light.flicker.w)) * 6.2831853;

            float wave = (0.50 * sin(t)) +
                         (0.27 * sin(t * 2.37)) +
                         (0.15 * sin(t * 5.11)) +
                         (0.08 * sin(t * 9.73));

            return light.flicker.y + (light.flicker.x * wave);
        }

        // Which lights reach a point, as a range into the grid's index list.
        //
        // Clamped rather than refused at the edges. A character standing a hair outside the
        // room's own bounding box — which happens, because the box is the geometry's and a
        // walk cycle swings an arm past it — is lit by the cell next to them rather than by
        // nothing at all, which is the difference between a seam and a black silhouette.
        void CellAt(vec3 position, out int first, out int last)
        {
            vec3 local = (position - frame.gridOrigin.xyz) / max(frame.gridOrigin.w, 1e-4);
            ivec3 counts = ivec3(frame.gridCounts.xyz);

            ivec3 at = clamp(ivec3(floor(local)), ivec3(0), max(counts - 1, ivec3(0)));
            int index = ((at.z * counts.y) + at.y) * counts.x + at.x;

            first = cells.at[index];
            last = cells.at[index + 1];
        }

        // The rig the artists authored, evaluated directly. Falloff is linear between the
        // light's start and end distances: that is what 3ds Max's linear decay did and what
        // these numbers were tuned against, and inverse-square would darken every room.
        //
        // `wobble` comes back as the part of that total a fire is responsible for moving:
        // the sum over the flames of what each contributes *away from* where it settles.
        // It is what lets a room that is lit by its 1999 bake still show a fire — the bake
        // holds the fire's average light and cannot move, so the movement is added on top
        // of it. Zero in a room with no fire in it, and zero for every steady light.
        vec3 EvaluateRig(
            Surface surface, vec3 position, vec3 normal, vec3 toEye,
            int shadowed, int shadowSamples, out vec3 wobble)
        {
            vec3 total = vec3(0.0);
            wobble = vec3(0.0);
            int traced = 0;

            // The lights that reach where this fragment is, rather than every light in the
            // room. The cell is a lookup on the position, the list inside it is ordered
            // brightest first, and both of those matter: the loop is short, and the few
            // lights that can afford a shadow ray are the ones worth tracing.
            int first = 0;
            int last = 0;
            CellAt(position, first, last);

            for (int slot = first; slot < last; slot++)
            {
                Light light = rig.lights[reaching.lights[slot]];

                vec3 toLight = light.positionAndStart.xyz - position;
                float distance = max(length(toLight), 0.0001);
                vec3 direction = toLight / distance;

                vec3 response =
                    Shade(surface, normal, toEye, direction, light.cone.w, distance);
                if (response == vec3(0.0))
                {
                    continue;
                }

                float start = light.positionAndStart.w;
                float end = light.directionAndEnd.w;
                float reach = clamp((end - distance) / max(end - start, 0.001), 0.0, 1.0);

                // Squared, not linear. The authored range is respected either way, but a
                // linear ramp spreads a lamp's light evenly across a whole room and the
                // result is flatter than the bake it replaces. Squaring concentrates it
                // near the source, which is both closer to how light behaves and closer
                // to what the artists' own bakes look like.
                float attenuation = reach * reach;

                // A distant key — the sun, the moon, the sky fill — has no falloff at
                // all. Its stored range is leftover data that cannot reach the scene, so
                // applying it does not dim the light, it deletes it. The room and the
                // people standing in it read this the same way, which is the point: a
                // character lit by a different set of lights from the wall behind them
                // never looks like they are in the room. See GpuLight.IsDistantKey.
                if (light.cone.z >= 1.5)
                {
                    attenuation = 1.0;
                }

                if (attenuation <= 0.0)
                {
                    continue;
                }

                float cone = 1.0;
                if (mod(light.cone.z, 2.0) > 0.5)
                {
                    float aligned = dot(-direction, light.directionAndEnd.xyz);
                    cone = smoothstep(light.cone.y, light.cone.x, aligned);
                }

                vec3 contribution = light.colorAndIntensity.rgb * light.colorAndIntensity.w *
                                    attenuation * cone * response;

                float visibility = 1.0;

                #ifdef RAY_TRACING
                // Spend the ray budget on the lights that are actually lighting this
                // pixel, not on the first few of the array. A scene's rig is sorted by
                // brightness times reach, which puts the sun and the streetlights at the
                // front — and from inside a hotel room every one of them is behind a wall,
                // so the budget went entirely on rays that returned "occluded" for the
                // whole image while the lamp overhead, further down the array, was never
                // tested at all. That is why nothing in a room cast a shadow.
                if (traced < shadowed && max(contribution.r, max(contribution.g, contribution.b)) > kShadowFloor)
                {
                    traced++;
                    visibility =
                        Unblocked(position, normal, light, toLight, distance, shadowSamples);
                }
                #endif

                // How much of its own brightness this light is showing now. One for the
                // 99.7% of the corpus's lights that stand still, and the arithmetic below
                // is then exactly what it was before fires moved.
                float flicker = Flicker(light);

                total += contribution * flicker * visibility;

                // The same term measured from where the light settles rather than from
                // zero. For a light the artists put in a flame that is its swing about
                // their own brightness; for one synthesized for a fire they left dark it
                // is the whole of it, because such a light settles at nothing. Both come
                // out as contribution * swing * wave, which is why one line does both.
                wobble += contribution * (flicker - light.flicker.y) * visibility;
            }

            // A fire below its average takes light away, and where a room is bright with
            // little else it can take away more than there is. Nothing in the picture is
            // negative light.
            return max(total, vec3(0.0));
        }

        // A tangent frame, built from the screen-space derivatives of position and texture
        // coordinate rather than stored on the vertex.
        //
        // Stored tangents would have to be rebuilt every frame: GK3's characters have no
        // skeleton, so an .ACT clip rewrites their vertex positions on every frame of every
        // animation, and a tangent computed at load would be stale the moment anybody moved.
        // A derivative frame is correct for free, on deforming and rigid geometry alike.
        //
        // Built once per fragment and handed to both the normal and the parallax. It used
        // to be built twice per fragment, identically, from six derivatives each.
        struct SurfaceFrame
        {
            // Normalised, along +U and +V, with the interpolated normal completing them.
            vec3 tangent;
            vec3 bitangent;
            vec3 normal;

            // How much world one unit of texture coordinate is worth, along U and along V.
            // This is the length the Gram-Schmidt step throws away, and keeping it is what
            // lets a depth authored in world units mean the same thing on every surface.
            vec2 world;

            // False where the surface is edge-on or its coordinates do not vary, which
            // happens at silhouettes and on the flat-shaded helpers. Dividing by zero
            // there is a NaN across a whole triangle; the geometric normal is invisible.
            bool valid;
        };

        SurfaceFrame FrameAt(vec3 geometric)
        {
            SurfaceFrame surface;
            surface.tangent = vec3(0.0);
            surface.bitangent = vec3(0.0);
            surface.normal = geometric;
            surface.world = vec2(0.0);
            surface.valid = false;

            // The *fine* derivatives, and that is not a preference. A plain dFdx is
            // whichever of the two the implementation likes: Vulkan takes it fine here and
            // Direct3D takes it coarse, so the same frame came out of the same shader
            // differently on the two backends — a coarse derivative is one value for a
            // whole two-by-two quad, which is a tangent frame three pixels in four did not
            // ask for. Asking for fine says what this wants anyway, since the frame is
            // meant to be per-pixel.
            vec3 dpx = dFdxFine(inWorld);
            vec3 dpy = dFdyFine(inWorld);
            vec2 dtx = dFdxFine(inTexCoord);
            vec2 dty = dFdyFine(inTexCoord);

            float area = (dtx.x * dty.y) - (dty.x * dtx.y);

            if (abs(area) < 1e-12)
            {
                return surface;
            }

            vec3 alongU = ((dpx * dty.y) - (dpy * dtx.y)) / area;
            vec3 alongV = ((dpy * dtx.x) - (dpx * dty.x)) / area;

            if (any(isnan(alongU)) || any(isnan(alongV)))
            {
                return surface;
            }

            surface.world = vec2(length(alongU), length(alongV));

            if (min(surface.world.x, surface.world.y) < 1e-6)
            {
                return surface;
            }

            // Gram-Schmidt against the interpolated normal, so the frame stays square even
            // where the derivatives are noisy.
            surface.tangent = normalize(alongU - (geometric * dot(geometric, alongU)));

            if (any(isnan(surface.tangent)))
            {
                return surface;
            }

            surface.bitangent = cross(geometric, surface.tangent);
            surface.valid = true;

            return surface;
        }

        vec3 PerturbedNormal(SurfaceFrame surface, vec2 uv, float strength)
        {
            // Two channels, not three. BC5 keeps only X and Y — it has no third channel to
            // keep — and Z is recovered from them, which is exact for a unit vector in
            // tangent space because Z is never negative there. An uncompressed map stores a
            // Z as well, and reconstructing it rather than reading it gives the same answer
            // to within a rounding step, so both sources take this one path.
            vec2 mapped = texture(normalTexture, uv).xy;

            // Scaled in the tangent plane, which is the right place: pulling X and Y towards
            // zero and letting Z follow tilts the normal back towards the surface without
            // ever unnormalising it. Everything in a generated map is invented, so how much
            // of it to believe is a per-material decision rather than a constant.
            vec2 tangentXY = ((mapped * 2.0) - 1.0) * strength;

            vec3 tangentNormal = vec3(
                tangentXY, sqrt(max(0.0, 1.0 - dot(tangentXY, tangentXY))));

            // Surfaces with no map are given a flat one, and eight bits cannot encode
            // exactly a half: 128 decodes to 0.0039 rather than 0. The tolerance is one
            // step of an eight-bit channel, not an epsilon — a tighter test never fires,
            // which is how the first attempt at this ran the derivative maths on all 6,400
            // textures that have no map at all.
            if (max(abs(tangentNormal.x), abs(tangentNormal.y)) <= (1.0 / 255.0))
            {
                return surface.normal;
            }

            if (!surface.valid)
            {
                return surface.normal;
            }

            // The frame is built from the *interpolated* coordinate, not the parallax-offset
            // one. A derivative taken across an offset that itself varies per pixel measures
            // the offset as well as the surface, and the frame comes out skewed wherever the
            // relief is steepest — which after a march is everywhere the relief is.
            return normalize(
                mat3(surface.tangent, surface.bitangent, surface.normal) * tangentNormal);
        }

        // How many steps the march takes looking straight at a surface, and how many at
        // grazing incidence.
        //
        // The ray crosses more of the field per unit of depth the further from head-on it
        // arrives, so a fixed count that is generous looking down at a floor stairsteps
        // visibly looking along one — and looking along a floor is how a street is seen.
        // The cost is a BC4 tap per step, which is the cheapest tap there is.
        const int kParallaxNear = 8;
        const int kParallaxFar = 24;

        // Where to sample a surface so that its relief looks like relief.
        //
        // Parallax occlusion mapping: march along the view ray through the height field and
        // sample where the ray first meets it. The cheaper single step — offset once by the
        // height at the coordinate the ray entered on — is exact only where the field is
        // flat, and wrong by more the further from head-on the surface is looked at. That is
        // precisely the case a floor is: a cobbled street seen along its length is where the
        // single step failed hardest, and it is what this is for.
        //
        // The march is in the field's own parameter. <c>s</c> is the sampled value, a half
        // is the modelled surface, and the view ray crosses the polygon at s = 0.5 by
        // construction, so the coordinate at any s is the entry coordinate offset by
        // (0.5 - s) spans. Walking s down from one — above everything the field can be —
        // the hit is the first step at which the field has risen to meet the ray.
        //
        // Zero depth returns the coordinate untouched, which is every surface with no map.
        vec2 ParallaxCoord(SurfaceFrame surface, vec3 toEye, float depth)
        {
            if (depth <= 0.0 || !surface.valid)
            {
                return inTexCoord;
            }

            // The eye in tangent space. Its Z is how head-on the surface is being looked at,
            // and dividing by it is what makes the offset grow towards grazing incidence —
            // clamped, because at the horizon it grows without bound and the surface tears.
            vec3 eye = vec3(
                dot(toEye, surface.tangent),
                dot(toEye, surface.bitangent),
                dot(toEye, surface.normal));

            float facing = max(abs(eye.z), 0.35);

            // How far the coordinate travels for one whole unit of the field: a depth in
            // world units, converted through this surface's own tiling into the texture
            // coordinates the march steps in.
            vec2 span = (eye.xy / facing) * (depth / surface.world);

            if (dot(span, span) < 1e-14)
            {
                return inTexCoord;
            }

            int count = int(mix(float(kParallaxFar), float(kParallaxNear), abs(eye.z)));

            // Not "step": GLSL has a function by that name and shadowing it here would
            // compile and read as the function everywhere else.
            float stride = 1.0 / float(count);

            // Explicit derivatives, because the march samples at coordinates that vary per
            // pixel inside a loop and an implicit level of detail is undefined in control
            // flow that is not uniform across the quad. The entered coordinate's
            // derivatives are the right ones in any case: the footprint being filtered is
            // the surface's, not the march's.
            // Not named ddx and ddy, which is what they are. SPIRV-Cross translates dFdx
            // into the HLSL intrinsic of that name, and a local called ddx then shadows the
            // intrinsic that the next line needs - "type float2 does not provide a call
            // operator", from a shader nobody wrote. Vulkan never sees the collision.
            //
            // Fine, for the reason FrameAt gives: a plain dFdx is coarse on one backend and
            // fine on the other.
            vec2 alongX = dFdxFine(inTexCoord);
            vec2 alongY = dFdyFine(inTexCoord);

            float s = 1.0;
            vec2 uv = inTexCoord - (span * 0.5);
            float sampled = textureGrad(heightTexture, uv, alongX, alongY).r;

            float previous = sampled;
            vec2 wasAt = uv;

            for (int i = 0; i < count && sampled < s; i++)
            {
                previous = sampled;
                wasAt = uv;

                s -= stride;
                uv += span * stride;
                sampled = textureGrad(heightTexture, uv, alongX, alongY).r;
            }

            // Refine between the last two steps. The field is above the ray at one and
            // below it at the other, so the crossing is a linear solve — which is what
            // takes the march from visibly stepped to smooth without more taps.
            float after = sampled - s;
            float before = previous - (s + stride);
            float weight = clamp(after / max(after - before, 1e-6), 0.0, 1.0);

            return mix(uv, wasAt, weight);
        }

        void main()
        {
            // The reflection pass, and the two things it has to refuse.
            //
            // Everything behind the glass. The reflected camera stands on the far side of
            // the mirror, so the wall the mirror hangs on is between it and the room; drawn,
            // it fills the whole reflection with the inside of a wall. This is the cheap
            // half of an oblique near plane and does the same job — the expensive half buys
            // depth precision that a reflection sampled once does not need.
            //
            // And the mirror itself. From behind a mirror there is no mirror to see, and
            // this is also what stops the glass reading an image of itself out of a target
            // that has not been drawn yet.
            if (frame.mirrorPlane.xyz != vec3(0.0))
            {
                if (dot(frame.mirrorPlane.xyz, inWorld) + frame.mirrorPlane.w < 0.0 ||
                    mod(floor(draw.shading.z * 0.25), 2.0) > 0.5)
                {
                    discard;
                }
            }

            vec3 geometric = normalize(inNormal);
            vec3 toEye = normalize(frame.cameraPosition.xyz - inWorld);

            // A character or a prop rather than the room. It decides which instances a
            // ray leaving this pixel may hit, and nothing else: the lighting itself is the
            // same for both, deliberately.
            //
            // Read as a bit and not as a magnitude. This was `>= 1.5`, which is the same
            // answer only while 2 is the highest flag in the word; the mirror bit is 4, and
            // a magnitude test turns every mirror in the game into a character as far as
            // the shadow rays are concerned.
            bool isModel = mod(floor(draw.shading.z * 0.5), 2.0) > 0.5;

            // A mirror: a surface whose reflection is meant to be rendered rather than
            // painted on it. GK3 has a handful and every one is a photograph of a
            // reflection on a card — the temple's two mirrors carry a blurred picture of
            // their own room, the bathroom's hand mirror is a flat grey oval.
            bool isMirror = mod(floor(draw.shading.z * 0.25), 2.0) > 0.5;

            // The ground of a room that is out of doors. Read as a bit, like the three
            // below it, and paired with a strength in wind.y that says how far this
            // particular ground may go. See GroundVariation.
            bool isGround = mod(floor(draw.shading.z * 0.125), 2.0) > 0.5;

            // One frame for both the march and the normal, built from the coordinate the
            // fragment arrived with.
            SurfaceFrame basis = FrameAt(geometric);

            vec2 uv = ParallaxCoord(basis, toEye, draw.shading.w);

            vec4 sampled = texture(baseColor, uv);
            vec3 albedo = sampled.rgb;

            // GK3 keys transparency on magenta. It is converted to alpha before upload, so
            // the test here is on alpha — which filters and mips gracefully — with the
            // colour test kept as a backstop for anything the conversion missed.
            if (sampled.a < 0.5 || distance(albedo, vec3(1.0, 0.0, 1.0)) < 0.1)
            {
                discard;
            }

            // A running computer, if this surface is one. Over the glass and nowhere else,
            // and nothing at all for every other surface in the game — the rectangle that
            // says where the glass is has no area for them, which Raster tests first.
            //
            // Here rather than after the shading, so the screen is a brighter *picture*
            // rather than a brighter pixel: what a lamp adds to it, what an occlusion term
            // takes away, and what a temporal filter is told it moved all still follow from
            // one albedo. A screen the room happens to be dark around is still lit by its
            // own phosphor, because a self-lit surface returns this albedo untouched.
            albedo = Raster(albedo, uv, frame.tuning.y);

            // A shell of a coat keeps only what a hair still reaches. The innermost shell
            // is the skin and is not tested: something has to be solid under the fur, or
            // the animal is a cloud with a floor visible through it.
            if (draw.fur.x > 0.0 && !InStrand(uv, draw.fur.x))
            {
                discard;
            }

            // Under a coat it is dark, and the deeper in the darker. This is the whole of
            // the fur's self-shadowing and it is worth more than it costs: without it the
            // shells are twelve equally lit copies of the same surface and the coat reads
            // as a smear rather than as something with hairs in it.
            //
            // It applies to the skin shell too, which is the point — the skin is the part
            // most buried. `fur.y` is what says there is a coat at all, so nothing without
            // one is touched.
            if (draw.fur.y > 0.0)
            {
                albedo *= mix(0.45, 1.0, draw.fur.x);
            }

            // Both extra targets, written before anything can return. A fragment that
            // leaves an output alone does not leave it cleared — it leaves it undefined,
            // and the self-lit return below used to hand a filter whatever was in the
            // register: every lamp, and the painted street through the hotel window,
            // claiming to have crossed the screen since the last frame.
            vec3 normal = PerturbedNormal(basis, uv, draw.material.w);

            // The ORM map, and the material's own numbers under it. The map multiplies
            // rather than replaces, which is what keeps a roughness corrected in the edit
            // layer meaningful once a generated map arrives for the same surface; the
            // neutral map is one in both channels, so a surface without one gets its
            // measured finish unchanged.
            vec3 orm = texture(ormTexture, uv).rgb;

            // Zero reflectance means no ORM map, which means no measured finish and so no
            // specular lobe at all. Not a fudge: without a map the roughness is a
            // classifier's guess at median confidence 0.32, and GK3's diffuse textures
            // already have their highlights painted into them, so a physical lobe over a
            // painted one counts the same light twice.
            float sheen = draw.material.z > 0.0001 ? 1.0 : 0.0;

            Surface surface;
            surface.albedo = albedo;
            surface.occlusion = orm.r;
            surface.sheen = sheen;

            // The map where there is one, the material's own number where there is not —
            // and not the two multiplied together.
            //
            // Multiplying is the glTF convention, where the material's roughness is a
            // *factor* that defaults to one and the map carries the value. Here it is not a
            // factor: `material-library.json` holds a classifier's estimate of the same
            // quantity the map estimates, so multiplying two independent answers to one
            // question squares the glossiness. Gabriel's skin is 0.55 in the library and
            // 0.56 in his map, and 0.31 is polished plastic.
            //
            // A *negative* roughness outranks both: it says a person corrected this surface
            // after looking at the room, and a correction has to beat a measurement or the
            // edit layer cannot fix a generated map that is wrong about what the surface is.
            bool corrected = draw.material.x < 0.0;

            surface.roughness = clamp(
                corrected ? -draw.material.x : mix(draw.material.x, orm.g, sheen), 0.03, 1.0);

            surface.metalness = clamp(
                corrected ? draw.material.y : mix(draw.material.y, orm.b, sheen), 0.0, 1.0);

            // Ground last, so that it varies the finished surface — the measured finish,
            // whatever the ORM map corrected in it, and the colour the march landed on —
            // rather than something half assembled. Through a local, because writing to a
            // struct's field through an out parameter is legal in GLSL and is one of the
            // things SPIRV-Cross has to take apart to reach HLSL.
            if (isGround)
            {
                float grounded = surface.roughness;

                // Into the local as well as into the surface, and that is not tidiness:
                // what reaches the screen below is this local, and the struct is what the
                // rig's own terms read. Varying one and not the other lights a ground the
                // viewer never sees.
                albedo = Ground(albedo, uv, draw.wind.y, grounded);

                surface.albedo = albedo;
                surface.roughness = grounded;
            }

            // A dielectric reflects a few per cent of what hits it head-on, the same in
            // every channel; a metal reflects most of it, tinted by its own colour. 0.08
            // times the material's reflectance puts the usual 0.5 at 0.04, which is glass,
            // water and most everything else that is not a conductor.
            //
            // The reflectance arrives as zero for a surface with no ORM map, which switches
            // the specular lobe off entirely. That is deliberate and it is the difference
            // between an enhancement and a regression: without a map the roughness is a
            // classifier's guess at median confidence 0.32, and GK3's diffuse textures
            // already have their highlights painted into them, so a physical lobe on top
            // of a painted one counts the same light twice. Gabriel's skin is guessed at
            // 0.55 — glossy enough to give a face a plastic sheen from every one of a
            // room's sixty-three lamps.
            surface.f0 = mix(
                vec3(0.08 * draw.material.z), albedo, surface.metalness);

            // Alpha is how rough this surface is, which is what decides whether a
            // reflection is worth tracing off it and how tightly to gather one. The
            // shaded roughness, so a map that smooths a surface is a surface the
            // reflection pass will consider.
            //
            // <b>Negative on a model.</b> Roughness is clamped to at least 0.03, so the
            // sign is free and it is the one thing the tracing pass needs to know that
            // nothing else in the frame carries: a shadow ray leaving a character has to
            // skip characters, because GK3's people are a stack of overlapping shells and
            // a ray leaving the shirt hits the arm inside it. Whoever reads this channel
            // for a roughness takes its absolute value; see RayTracingScene.MaskFor.
            //
            // <b>A mirror reports itself matte.</b> Not because it is — it is the smoothest
            // thing in the game — but because the pass that reads this channel is a
            // screen-space march, and a mirror on a wall facing the player shows what is
            // behind the camera, which is the one thing a screen-space march cannot fetch.
            // Left smooth, `MIRRORLEFT1` at roughness 0.08 is marched every frame, finds
            // almost nothing, and smears what it does find over a texture that already has
            // a reflection painted on it. The glass belongs to the planar pass; the frame
            // around it, which is drawn from the same texture, is ordinary silverwork and
            // keeps the roughness it measured.
            float reported = isMirror && InsideGlass(uv, draw.wind.w)
                ? 1.0
                : surface.roughness;

            #ifdef DLSS_RR_GUIDES
            // Linear, unlit material values at the same sample as depth and motion.
            // The engine encodes a model bit in the sign of normal.w. Never give that
            // negative roughness to the reconstruction network.
            vec3 diffuseGuide = surface.albedo * (1.0 - surface.metalness);
            float NoV = clamp(dot(normal, toEye), 0.0, 1.0);
            vec3 specularGuide = mix(surface.f0, Fresnel(NoV, surface.f0),
                                     1.0 - surface.roughness) * surface.sheen;
            rrDiffuse = vec4(clamp(diffuseGuide, 0.0, 1.0), 1.0);
            rrSpecular = vec4(clamp(specularGuide, 0.0, 1.0), 1.0);
            rrNormalRoughness = vec4(normalize(normal), clamp(abs(reported), 0.0, 1.0));
            #endif

            // A stain on the room rather than a part of it: the shadow under a parked
            // moped, the blood on ARM's floor, the dark glass in LHE's windows. Drawn last,
            // writing no depth, and blended into every target as `destination * source` --
            // which is what makes it a stain and not a sticker, and which is the factor pair
            // the original uses for its whole translucent pass.
            //
            // <b>White is how it declines to touch a channel.</b> The blend is the same on
            // all four targets, so the normal, the motion vector and the traced light are
            // each multiplied by one and come out of this draw exactly as they went in. The
            // alternative is a per-target write mask, which needs a device feature Vulkan
            // does not promise and which nothing else here asks for.
            if (mod(floor(draw.shading.z * 0.0625), 2.0) > 0.5)
            {
                outColor = vec4(albedo, 1.0);
                outNormalTarget = vec4(1.0);
                outMotion = vec2(1.0);
                #ifdef DLSS_RR_GUIDES
                // Modulated decals darken the base colour only.
                rrDiffuse = vec4(albedo, 1.0);
                rrSpecular = vec4(1.0);
                rrNormalRoughness = vec4(1.0);
                #endif

                #ifdef RAY_TRACING
                outDirect = vec4(1.0);
                #endif

                return;
            }

            outNormalTarget = vec4(normal, isModel ? -reported : reported);
            outMotion = vec2(0.0);

            #ifdef RAY_TRACING
            outDirect = vec4(0.0);
            #endif

            // In pixels, and from this frame back to the last, which is the direction a
            // filter reads it in: "the pixel I want from the last frame is this far away".
            //
            // Where the fragment is now comes from gl_FragCoord rather than from its own
            // interpolated clip position. The two agree to within a rounding error, but
            // clip positions on distant geometry are large enough that subtracting two of
            // them leaves nothing but that error. A surface that was behind the previous
            // camera keeps the zero: it had no previous pixel to point at.
            if (inPreviousClip.w > 1e-4)
            {
                vec2 there = inPreviousClip.xy / inPreviousClip.w;

                // This frame's jitter added back. The previous position was projected
                // without one and this fragment's coordinate carries this frame's, so the
                // raw difference is the movement plus the offset between two sample points
                // inside the same pixel. Left in, every temporal upscaler sees the whole
                // screen shaking by half a pixel whether or not anything moved, and spends
                // its disocclusion budget on it.
                outMotion =
                    ((there * 0.5 + 0.5) * frame.tuning.zw) - gl_FragCoord.xy + frame.exposure.xy;
            }

            // A surface the bake never lit: a bulb, a shade with a lamp inside it, the
            // painted view through a window. The original binds a white lightmap and a
            // multiplier of one for these, which comes out as the texture untouched, and
            // no amount of ray tracing should dim something that is its own light source.
            // The glass, which shows the room reflected and not the picture painted on it.
            // Beside the self-lit return and for the same reason: what is written here is
            // finished light, and running it through the rig would light a reflection that
            // arrived already lit.
            //
            // The frame around the glass is not this. It is drawn from the same texture and
            // falls through to ordinary shading, which is what keeps the artists' silverwork
            // on a mirror whose middle the renderer has taken over.
            if (isMirror && InsideGlass(uv, draw.wind.w))
            {
                outColor = vec4(
                    texture(mirrorReflection, gl_FragCoord.xy / frame.tuning.zw).rgb, 0.0);
                return;
            }

            if (mod(draw.shading.z, 2.0) > 0.5)
            {
                // Alpha says how much occlusion applies to this pixel: none, here. A bulb
                // does not get darker for being in a corner.
                //
                // And it is the one thing in the room allowed above white. In SDR the gain
                // is one and this is the texture untouched, as it has always been; with an
                // HDR display to write to, a lamp is several times the brightness of the
                // wall it lights and there is finally somewhere to put that.
                outColor = vec4(albedo * frame.exposure.z, 0.0);
                return;
            }

            float useLightmap = draw.shading.x;
            vec3 baked = texture(lightmapTexture, inLightmapCoord).rgb * draw.shading.y;

            // Ambient occlusion applies to the ambient term and to nothing else. It is a
            // statement about light arriving from everywhere at once, and multiplying a
            // direct light by it darkens a surface the lamp can plainly see.
            vec3 ambient = frame.ambientFloor.rgb * surface.occlusion;

            int shadowed = int(frame.rays.x);
            int occlusionRays = int(frame.rays.y);
            int shadowSamples = max(int(frame.rays.z), 1);
            float bakedWeight = frame.rays.w;

            bool tracing = shadowed > 0 || occlusionRays > 0;

            if (!tracing)
            {
                // No rays: scene geometry is exactly what the 1999 renderer showed, and
                // anything without a lightmap is lit by the rig with no shadows.
                // The rig's term already carries the albedo, because a metal's specular is
                // tinted and its diffuse does not exist — which is exactly the distinction
                // multiplying afterwards would throw away. The fallback has no rig to shade
                // against and stays the Lambert it always was.
                vec3 wobble = vec3(0.0);

                vec3 direct = rig.counts.x > 0.5
                    ? EvaluateRig(surface, inWorld, normal, toEye, 0, 1, wobble)
                    : albedo *
                      (vec3(0.35) + (0.65 * max(dot(normal, -frame.lightDirection.xyz), 0.0)));

                // The bake, and the part of it a fire is moving. This is the only branch
                // that needs saying twice: it is the one where the lightmap *replaces* the
                // rig rather than standing beside it, so a room lit entirely by its 1999
                // bake would otherwise have a fire in it that lit nothing. The two
                // branches below add the rig in full and already carry the flicker.
                //
                // Clamped, because a fire below its average takes light away and a wall
                // the artists left almost black has none to give.
                outColor = vec4(
                    mix((albedo * ambient) + direct,
                        max((albedo * baked) + wobble, vec3(0.0)),
                        useLightmap),
                    1.0);

                return;
            }

            #ifdef RAY_TRACING
            // Neither term is occluded here. Both occlusions are traced once a pixel and
            // filtered over many frames, and neither is available until this pass has
            // finished.
            //
            // Whether the bake is here at all is the tier's decision. Medium and High
            // light the room outright — Plan/04 P10, "the RT and enhanced tiers light
            // scenes from the rig, the compatibility tier keeps baked lightmaps" — and at
            // those tiers this is the ambient floor and nothing else. Low keeps the bake,
            // for hardware that can trace a few shadow rays and no more.
            //
            // A bake is light computed once for a room with nobody in it. Keeping it is
            // what made a character's shadow so faint: a shadow can only take away the
            // share of a surface the rig accounts for, and the bake was holding the rest.
            float lit = useLightmap * step(0.001, bakedWeight);

            // Where the bake is not the lighting, it is still the best map anybody has of
            // where the light in this room goes. The artists spent 1999 deciding that the
            // wall by the sconce is warm and the corner behind the screen is not, and
            // throwing all of it away flattened the dining room: the sconces went dark, the
            // tablecloths turned from cream to grey, and a room full of lamps had almost no
            // contrast in it.
            //
            // So it modulates the ambient floor rather than adding to it. Nothing here is a
            // second copy of the direct light the rig computes — the term is still ambient,
            // still subject to occlusion, and still never subtracted against. What it gains
            // is shape and colour: bright where the artists put brightness, dim in the
            // corners they left dim, and warm where they painted warmth.
            float hint = frame.ambientFloor.w * useLightmap;

            vec3 shaped = mix(
                vec3(1.0),
                vec3(kHintFloor) + (baked * kHintScale),
                hint);

            // How much of that shaped floor is the bake's doing.
            //
            // The floor under the hint is there so a corner the artists left black reads as
            // a corner rather than a hole; it is ambient in the ordinary sense and nothing
            // standing here can take it away. Everything above it is the bake, and the bake
            // is a record of how much light reached this spot in 1999 from these same
            // lamps. Somebody standing in front of them now is stopping that light too, and
            // the compositing pass is the only place that knows it — see the residual
            // there.
            //
            // Written this way round, as the share that *may* be taken, because zero is
            // then the answer for everything this pass does not write: the sky, which is
            // not a surface, and a bulb, which nobody dims by standing in front of it. Both
            // read the target's cleared alpha, and the safe reading of "nothing was said
            // here" is "there is nothing here to take away".
            float share = mix(
                0.0,
                1.0 - (kHintFloor / max(dot(shaped, vec3(0.2126, 0.7152, 0.0722)), 1e-4)),
                hint);

            // Alpha says what this term is, because the compositing pass treats the three
            // differently: zero for a surface that carries its own brightness, a half for
            // the ambient floor, one for a bake. Only a bake is a second copy of what the
            // rig is computing, and only a bake may be subtracted against.
            outColor = vec4(
                albedo * mix(ambient * shaped, baked, lit), lit > 0.5 ? 1.0 : 0.5);

            // The rig's light, and in the spare channel how much of the indirect term above
            // a moving thing may not touch. A fire's movement is already in here, because
            // this term is the rig itself rather than a bake standing in for it.
            vec3 unused = vec3(0.0);

            outDirect = vec4(EvaluateRig(surface, inWorld, normal, toEye, 0, 1, unused), share);
            #else
            // Indirect light. There is no gathered bounce, so the bake stands in for it,
            // scaled down because it also contains the direct light computed afresh.
            vec3 indirect = mix(ambient, baked * useLightmap, bakedWeight * useLightmap);
            vec3 unused = vec3(0.0);

            outColor = vec4(
                (albedo * indirect) + EvaluateRig(surface, inWorld, normal, toEye, 0, 1, unused),
                1.0);
            #endif
        }
        """;

    /// <summary>Builds a stage's source.</summary>
    /// <param name="fragment">True for the fragment stage, false for the vertex stage.</param>
    /// <param name="rayTracing">Whether the ray-tracing paths are compiled in.</param>
    /// <param name="reconstruction">Emit additional material targets for the RR pass.</param>
    /// <returns>Complete GLSL.</returns>
    public static string Compose(bool fragment, bool rayTracing, bool reconstruction = false)
    {
        string header = rayTracing
            ? "#version 460\n#extension GL_EXT_ray_query : require\n#define RAY_TRACING 1\n"
            : "#version 460\n";

        if (fragment && rayTracing && reconstruction)
        {
            header += "#define DLSS_RR_GUIDES 1\n";
        }

        return header + Common + "\n" + (fragment ? Fragment : Vertex);
    }
}
