namespace GK3Reborn.Rendering.Shaders;

// A reversible working range for the neural pass, before SR or after RR.
// Preserve the linear scene signal for the game's own HDR tone mapper.
internal static class NeuralColourShaders
{
    // RR outputs a steady image in display pixels. Fetch depth and motion from
    // the same jittered sample. Linear filtering here mixes foreground and
    // background at silhouettes. Motion itself is already free of jitter.
    internal const string Guides = """
        #version 460
        layout(set = 0, binding = 0) uniform sampler2D sceneDepth;
        layout(set = 0, binding = 1) uniform sampler2D sceneMotion;
        layout(push_constant) uniform Grid { vec4 scaleAndJitter; } grid;
        layout(location = 0) out float depthValue;
        layout(location = 1) out vec2 motionValue;
        void main()
        {
            vec2 scale = grid.scaleAndJitter.xy;
            vec2 xy = gl_FragCoord.xy / scale + grid.scaleAndJitter.zw;
            ivec2 p = clamp(ivec2(floor(xy)), ivec2(0), textureSize(sceneDepth, 0) - 1);
            depthValue = texelFetch(sceneDepth, p, 0).r;
            motionValue = texelFetch(sceneMotion, p, 0).rg * scale;
        }
        """;

    internal const string Encode = """
        #version 460
        layout(set = 0, binding = 0) uniform sampler2D scene;
        layout(location = 0) out vec4 result;
        void main()
        {
            vec3 c = max(texelFetch(scene, ivec2(gl_FragCoord.xy), 0).rgb, vec3(0));
            result = vec4(sqrt(c / (vec3(1) + c)), 1.0);
        }
        """;

    internal const string Decode = """
        #version 460
        layout(set = 0, binding = 0) uniform sampler2D enhanced;
        layout(set = 0, binding = 1) uniform sampler2D scene;
        layout(location = 0) out vec4 result;
        void main()
        {
            ivec2 p = ivec2(gl_FragCoord.xy);
            vec4 source = texelFetch(scene, p, 0);
            vec3 nr = clamp(texelFetch(enhanced, p, 0).rgb, 0.0, 0.995);
            vec3 newColour = nr * nr / (vec3(1) - nr * nr);
            // Avoid amplifying a small near-white change into an HDR flash.
            vec3 peak = max(source.rgb, newColour);
            float highlight = smoothstep(1.0, 5.0, max(peak.r, max(peak.g, peak.b)));
            result = vec4(mix(newColour, source.rgb, highlight), source.a);
        }
        """;
}
