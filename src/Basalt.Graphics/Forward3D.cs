// src/Basalt.Graphics/Forward3D.cs
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public sealed unsafe class Forward3D : IDisposable
{
    private struct FrameUbo
    {
        public float4x4 ViewProj;                               // 0
        public float4x4 LightVP0, LightVP1, LightVP2, LightVP3;  // 64..319
        public float4 CascadeSplits;                            // 320
        public float4 LightDir;                                 // 336
        public float4 LightColor;                               // 352
        public float4 CameraPos;                                // 368
        public float4 Ambient;                                  // 384  w = DebugCascades
        public float4 ShadowParams;                             // 400  x=maxR y=bias z=far w=enabled
        public float4 CascadeTexelWorld;                        // 416
        public float4 CascadeDepthRange;                        // 432
        public float4 ShadowTuning;                             // 448  x=LightSize y=NormalOffsetTexels z=MinKernelTexels w=MaxPenumbraWorld
        public float4 ShadowMisc;                               // 464  x=CascadeBlend y=ShadowFade z=SearchRadiusTexels
        public float4 LightCounts;              
        public float4 PointPosRange0, PointPosRange1, PointPosRange2, PointPosRange3,
                      PointPosRange4, PointPosRange5, PointPosRange6, PointPosRange7;
        public float4 PointColorInt0, PointColorInt1, PointColorInt2, PointColorInt3,
                      PointColorInt4, PointColorInt5, PointColorInt6, PointColorInt7;
    }                                                           // = 464

    private struct Push
    {
        public float4x4 Model;      // 0
        public float4 BaseColor;    // 64
        public float4 Params;       // 80: x=metallic y=roughness z=cascade w=alphaCutoff
        public float4 Emissive;     // 96: rgb
    }                               // = 112

    public float4 CascadeDistances = new(3f, 12f, 40f, 120f);
    public bool ShadowsEnabled = true;
    public bool DebugCascades = false;
    public float LightSize = 0.1f;
    public float MaxPenumbraWorld = 0.5f;
    public float ShadowBiasTexels = 2.0f;
    public float NormalOffsetTexels = 2.0f;
    public float MinKernelTexels = 0.5f;
    public float SearchRadiusTexels = 3.0f;
    public float ShadowFadeFraction = 0.05f;
    public float CascadeBlendFraction = 0.25f;
    public int ShadowKernelRadius = 2;
    private readonly VulkanRenderer _r;
    private readonly DeviceEx _device;
    private readonly HdrPipeline? _hdr;
    public ShadowMap Shadow { get; }
    private readonly Texture2D _white;
    private readonly VkDescriptorSetLayout _frameSetLayout;
    private readonly VkDescriptorPool _framePool;
    private readonly VkDescriptorSet[] _frameSets;
    private readonly VkBuffer[] _uboBuffers;
    private readonly VmaAllocation[] _uboAllocs;
    private readonly FrameUbo*[] _uboMapped;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _main;
    private readonly VkPipeline _mainDouble;
    private readonly VkPipeline _shadow;
    private readonly VkPipeline _shadowDouble;
    private readonly ShaderStages _mainShaders;
    private readonly ShaderStages _shadowShaders;
    private bool _disposed;
    public struct PointLight
    {
        public float3 Position;
        public float Range;
        public float3 Color;
        public float Intensity;
    }

    private static float RowLen(float a, float b, float c) => MathF.Sqrt(a * a + b * b + c * c);

    public readonly List<PointLight> PointLights = [];
    public float SunIntensity = 3.0f;
    public float3 AmbientSky = new(0.18f, 0.22f, 0.30f);
    public float3 AmbientGround = new(0.08f, 0.07f, 0.06f);
    public Forward3D(VulkanRenderer renderer, int shadowResolution = 2048, HdrPipeline? hdr = null)
    {
        _r = renderer;
        _device = renderer.Device;
        _hdr = hdr;
        Shadow = new ShadowMap(renderer, shadowResolution);
        _white = new Texture2D(renderer, 1, 1, new byte4[] { new(255, 255, 255, 255) });

        int n = renderer.FramesInFlight;
        Span<VkDescriptorSetLayoutBinding> bindings =
        [
            new() { Binding = 0, DescriptorType = VkDescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit },
            new() { Binding = 1, DescriptorType = VkDescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = VkShaderStageFlags.FragmentBit },
            new() { Binding = 2, DescriptorType = VkDescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = VkShaderStageFlags.FragmentBit },
        ];
        fixed (VkDescriptorSetLayoutBinding* pb = bindings)
            _frameSetLayout = _device.CreateDescriptorSetLayout(
                new VkDescriptorSetLayoutCreateInfo { BindingCount = 3, Bindings = pb }, null);

        Span<VkDescriptorPoolSize> sizes =
        [
            new() { Type = VkDescriptorType.UniformBuffer, DescriptorCount = n },
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = n * 2 },
        ];
        fixed (VkDescriptorPoolSize* ps = sizes)
            _framePool = _device.CreateDescriptorPool(
                new VkDescriptorPoolCreateInfo { MaxSets = n, PoolSizeCount = 2, PoolSizes = ps }, null);

        _frameSets = new VkDescriptorSet[n];
        _uboBuffers = new VkBuffer[n];
        _uboAllocs = new VmaAllocation[n];
        _uboMapped = new FrameUbo*[n];
        var uboSize = ByteSize.Of<FrameUbo>(1);

        for (int i = 0; i < n; i++)
        {
            renderer.Allocator.CreateBuffer(
                new VkBufferCreateInfo { Size = uboSize, Usage = VkBufferUsageFlags.UniformBufferBit },
                new VmaAllocationCreateInfo
                {
                    Usage = VmaMemoryUsage.Auto,
                    Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
                },
                out _uboBuffers[i], out _uboAllocs[i], out var info);
            _uboMapped[i] = (FrameUbo*)(void*)info.PMappedData;

            var layout = _frameSetLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            { DescriptorPool = _framePool, DescriptorSetCount = 1, SetLayouts = &layout };
            VkDescriptorSet set = default;
            _device.AllocateDescriptorSets(allocInfo, new Span<VkDescriptorSet>(&set, 1));
            _frameSets[i] = set;

            var bufInfo = new VkDescriptorBufferInfo
            { Buffer = _uboBuffers[i], Offset = new ByteSize64(0), Range = new ByteSize64(uboSize.Bytes) };
            var cmpInfo = new VkDescriptorImageInfo
            { Sampler = Shadow.Sampler, ImageView = Shadow.ArrayView(i), ImageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            var rawInfo = new VkDescriptorImageInfo
            { Sampler = Shadow.DepthSampler, ImageView = Shadow.ArrayView(i), ImageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            _device.UpdateDescriptorSets(
            [
                new VkWriteDescriptorSet { DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = VkDescriptorType.UniformBuffer, BufferInfo = &bufInfo },
                new VkWriteDescriptorSet { DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = VkDescriptorType.CombinedImageSampler, ImageInfo = &cmpInfo },
                new VkWriteDescriptorSet { DstSet = set, DstBinding = 2, DescriptorCount = 1, DescriptorType = VkDescriptorType.CombinedImageSampler, ImageInfo = &rawInfo },
            ], []);
        }

        const string frameBlock = """
            layout(set = 0, binding = 0) uniform Frame {
                mat4 viewProj;
                mat4 lightViewProj[4];
                vec4 cascadeSplits;
                vec4 lightDir;
                vec4 lightColor;
                vec4 cameraPos;
                vec4 ambient;
                vec4 shadowParams;
                vec4 cascadeTexelWorld;
                vec4 cascadeDepthRange;
                vec4 shadowTuning;
                vec4 shadowMisc;
                vec4 lightCounts;
                vec4 pointPosRange[8];
                vec4 pointColorIntensity[8];
            } frame;
            layout(push_constant) uniform Push { mat4 model; vec4 baseColor; vec4 params; vec4 emissive; } push;
            """;

        var mainVert = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            layout(location = 0) in vec3 position;
            layout(location = 1) in vec3 normal;
            layout(location = 2) in vec2 uv;
            {{frameBlock}}
            layout(location = 0) out vec3 worldPos;
            layout(location = 1) out vec3 worldNormal;
            layout(location = 2) out vec2 vUv;
            layout(location = 3) out float vViewDepth;
            void main() {
                vec4 wp = push.model * vec4(position, 1.0);
                worldPos = wp.xyz;
                worldNormal = normalize(mat3(push.model) * normal);
                vUv = uv;
                gl_Position = frame.viewProj * wp;
                vViewDepth = gl_Position.w;
            }
            """), ShaderKind.VertexShader);

        var mainFrag = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            layout(location = 0) in vec3 worldPos;
            layout(location = 1) in vec3 worldNormal;
            layout(location = 2) in vec2 vUv;
            layout(location = 3) in float vViewDepth;
            {{frameBlock}}
            layout(set = 0, binding = 1) uniform sampler2DArrayShadow shadowMap;
            layout(set = 0, binding = 2) uniform sampler2DArray shadowDepth;
            layout(set = 1, binding = 0) uniform sampler2D albedoTex;
            layout(location = 0) out vec4 outColor;


            int SelectCascade(float depth) {
                for (int i = 0; i < 4; i++)
                    if (depth < frame.cascadeSplits[i]) return i;
                return 3;
            }

            const float TEXEL_UV = 1.0 / {{Shadow.Resolution}}.0;
            const int R = {{ShadowKernelRadius}};
            const int SR = 2;                       // blocker search 5x5
            const float PI = 3.14159265359;

            float DistributionGGX(vec3 N, vec3 H, float rough) {
                float a = rough * rough;
                float a2 = a * a;
                float nh = max(dot(N, H), 0.0);
                float d = nh * nh * (a2 - 1.0) + 1.0;
                return a2 / max(PI * d * d, 1e-7);
            }

            float GeometrySchlick(float ndv, float rough) {
                float r = rough + 1.0;
                float k = (r * r) / 8.0;
                return ndv / (ndv * (1.0 - k) + k);
            }

            float GeometrySmith(vec3 N, vec3 V, vec3 L, float rough) {
                return GeometrySchlick(max(dot(N, V), 0.0), rough)
                     * GeometrySchlick(max(dot(N, L), 0.0), rough);
            }

            vec3 FresnelSchlick(float cosT, vec3 F0) {
                return F0 + (1.0 - F0) * pow(clamp(1.0 - cosT, 0.0, 1.0), 5.0);
            }

            vec3 FresnelRoughness(float cosT, vec3 F0, float rough) {
                return F0 + (max(vec3(1.0 - rough), F0) - F0) * pow(clamp(1.0 - cosT, 0.0, 1.0), 5.0);
            }

            vec3 ShadePBR(vec3 N, vec3 V, vec3 L, vec3 radiance,
                          vec3 albedo, float metallic, float rough, vec3 F0) {
                float nl = max(dot(N, L), 0.0);
                if (nl <= 0.0) return vec3(0.0);
                vec3 H = normalize(V + L);
                float D = DistributionGGX(N, H, rough);
                float G = GeometrySmith(N, V, L, rough);
                vec3  F = FresnelSchlick(max(dot(H, V), 0.0), F0);
                vec3 spec = (D * G * F) / (4.0 * max(dot(N, V), 0.0) * nl + 1e-4);
                vec3 kD = (vec3(1.0) - F) * (1.0 - metallic);
                return (kD * albedo / PI + spec) * radiance * nl;
            }
            float InterleavedGradientNoise(vec2 px) {
                return fract(52.9829189 * fract(dot(px, vec2(0.06711056, 0.00583715))));
            }

            float SampleShadow(int c, vec3 wp, vec3 N, float ndl) {
                float texelWorld = frame.cascadeTexelWorld[c];
                float depthRange = frame.cascadeDepthRange[c];

                vec3 sp = wp + N * frame.shadowTuning.y * texelWorld * (1.0 - ndl);
                vec4 sc = frame.lightViewProj[c] * vec4(sp, 1.0);
                vec3 p = sc.xyz / sc.w;
                p.xy = p.xy * 0.5 + 0.5;
                if (p.x < 0.0 || p.x > 1.0 || p.y < 0.0 || p.y > 1.0 || p.z < 0.0 || p.z > 1.0) return 1.0;

                float refZ = p.z - frame.shadowParams.y * texelWorld / depthRange;

                float sStep = frame.shadowMisc.z / float(SR) * TEXEL_UV;
                float blockerSum = 0.0, blockerCount = 0.0;
                for (int x = -SR; x <= SR; x++)
                    for (int y = -SR; y <= SR; y++) {
                        float d = texture(shadowDepth, vec3(p.xy + vec2(x, y) * sStep, float(c))).r;
                        if (d < refZ) { blockerSum += d; blockerCount += 1.0; }
                    }
                if (blockerCount < 1.0) return 1.0;
                float blocker = blockerSum / blockerCount;

                float distWorld = max(refZ - blocker, 0.0) * depthRange;
                float penWorld = clamp(distWorld * frame.shadowTuning.x,
                                       max(frame.shadowTuning.z * texelWorld, texelWorld * 0.25),
                                       frame.shadowTuning.w);

                float stepWorld = clamp(penWorld / float(R), texelWorld * 0.5, texelWorld * 2.0);
                float stepUv = stepWorld / texelWorld * TEXEL_UV;

                float ang = InterleavedGradientNoise(gl_FragCoord.xy) * 2.0 * PI;
                float ca = cos(ang), sa = sin(ang);
                mat2 rot = mat2(ca, -sa, sa, ca);
                float sum = 0.0, taps = 0.0;
                for (int x = -R; x <= R; x++)
                    for (int y = -R; y <= R; y++) {
                        vec2 o = vec2(x, y);
                        if (dot(o, o) > float(R * R) + 0.5) continue;
                        sum += texture(shadowMap, vec4(p.xy + rot * o * stepUv, float(c), refZ));
                        taps += 1.0;
                    }
                return sum / taps;
            }

            float ShadowFactor(vec3 wp, vec3 N, float ndl, float depth) {
                if (frame.shadowParams.w < 0.5) return 1.0;
                float dist = frame.shadowParams.z;
                if (depth >= dist) return 1.0;
                int c = SelectCascade(depth);
                float s = SampleShadow(c, wp, N, ndl);

                float edge = frame.cascadeSplits[c];
                float band = edge * frame.shadowMisc.x;
                if (c < 3 && depth > edge - band) {
                    float t = smoothstep(0.0, 1.0, (depth - (edge - band)) / band);
                    s = mix(s, SampleShadow(c + 1, wp, N, ndl), t);
                }
                float fade = max(frame.shadowMisc.y, 0.001);
                return mix(s, 1.0, smoothstep(dist * (1.0 - fade), dist, depth));
            }

            void main() {
                vec4 texel = texture(albedoTex, vUv);
                float alpha = texel.a * push.baseColor.a;
                if (push.params.w > 0.0 && alpha < push.params.w) discard;

                vec3 N = normalize(worldNormal);
                vec3 V = normalize(frame.cameraPos.xyz - worldPos);
                vec3 albedo = texel.rgb * push.baseColor.rgb;

                float metallic = clamp(push.params.x, 0.0, 1.0);
                float rough    = clamp(push.params.y, 0.04, 1.0);
                vec3  F0 = mix(vec3(0.04), albedo, metallic);

                vec3 L = normalize(-frame.lightDir.xyz);
                float ndl = max(dot(N, L), 0.0);
                float shadow = ShadowFactor(worldPos, N, ndl, vViewDepth);
                vec3 Lo = ShadePBR(N, V, L, frame.lightColor.rgb * frame.lightColor.w * shadow,
                                   albedo, metallic, rough, F0);

                int count = int(frame.lightCounts.x);
                for (int i = 0; i < 8; i++) {
                    if (i >= count) break;
                    vec3 d = frame.pointPosRange[i].xyz - worldPos;
                    float dist = length(d);
                    float range = frame.pointPosRange[i].w;
                    if (dist > range) continue;
                    vec3 Lp = d / max(dist, 1e-4);
                    float t = clamp(1.0 - pow(dist / range, 4.0), 0.0, 1.0);
                    float atten = (t * t) / (dist * dist + 1.0);
                    vec3 radiance = frame.pointColorIntensity[i].rgb * frame.pointColorIntensity[i].w * atten;
                    Lo += ShadePBR(N, V, Lp, radiance, albedo, metallic, rough, F0);
                }

                float hemi = N.y * 0.5 + 0.5;
                vec3 irradiance = mix(frame.lightCounts.yzw, frame.ambient.rgb, hemi);
                vec3 Fa = FresnelRoughness(max(dot(N, V), 0.0), F0, rough);
                vec3 kDa = (vec3(1.0) - Fa) * (1.0 - metallic);
                vec3 R = reflect(-V, N);
                vec3 specEnv = mix(frame.lightCounts.yzw, frame.ambient.rgb, R.y * 0.5 + 0.5);
                vec3 ambient = irradiance * albedo * kDa + specEnv * Fa * (1.0 - rough);

                vec3 color = ambient + Lo + push.emissive.rgb;

                if (frame.ambient.w > 0.5) {
                    vec3 tints[4] = vec3[4](vec3(1,0.4,0.4), vec3(0.4,1,0.4), vec3(0.4,0.6,1), vec3(1,1,0.4));
                    color = mix(color, tints[SelectCascade(vViewDepth)], 0.35);
                }
                outColor = vec4(color, alpha);
            }
            """), ShaderKind.FragmentShader);
        _mainShaders = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(mainVert), Presets.ShaderStage.Fragment(mainFrag)], null);

        var shadowVert = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            layout(location = 0) in vec3 position;
            layout(location = 1) in vec3 normal;
            layout(location = 2) in vec2 uv;
            {{frameBlock}}
            layout(location = 0) out vec2 vUv;
            void main() {
                int c = int(push.params.z);
                vUv = uv;
                gl_Position = frame.lightViewProj[c] * push.model * vec4(position, 1.0);
            }
            """), ShaderKind.VertexShader);
        var shadowFrag = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            layout(location = 0) in vec2 vUv;
            {{frameBlock}}
            layout(set = 1, binding = 0) uniform sampler2D albedoTex;
            void main() {
                if (push.params.w > 0.0) {
                    float alpha = texture(albedoTex, vUv).a * push.baseColor.a;
                    if (alpha < push.params.w) discard;
                }
            }
            """), ShaderKind.FragmentShader);
        _shadowShaders = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(shadowVert), Presets.ShaderStage.Fragment(shadowFrag)], null);

        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)112,
        };
        var texLayout = renderer.TextureSetLayout;
        _layout = _device.CreatePipelineLayout([_frameSetLayout, texLayout], [pushRange], null);

        var vertexInput = new VertexInput(1, 3).AddBindingWithAttributes<MeshVertex>(0, 0, VkVertexInputRate.Vertex);
        var colorFormat = hdr?.Format ?? renderer.ColorFormat;
        var depthFormat = hdr?.DepthFormat ?? renderer.DepthFormat;
        var shadowDepthFormat = Shadow.Format;
        var viewportState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
        var dynStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynamicState = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dynStates };
        var depthTest = new VkPipelineDepthStencilStateCreateInfo
        { DepthTestEnable = true, DepthWriteEnable = true, DepthCompareOp = VkCompareOp.LessOrEqual };

        var mainRendering = new VkPipelineRenderingCreateInfo
        { ColorAttachmentCount = 1, ColorAttachmentFormats = &colorFormat, DepthAttachmentFormat = depthFormat };
        var blendOff = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = false,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var blendState = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendOff };
        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.BackBit,
            FrontFace = VkFrontFace.Clockwise,
            LineWidth = 1f,
        };
        _main = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &mainRendering,
            StageCount = _mainShaders.Count,
            Stages = _mainShaders,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthTest,
            ColorBlendState = &blendState,
            Layout = _layout,
        }, null);
        raster.CullMode = VkCullModeFlags.None;
        _mainDouble = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &mainRendering,
            StageCount = _mainShaders.Count,
            Stages = _mainShaders,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthTest,
            ColorBlendState = &blendState,
            Layout = _layout,
        }, null);

        var shadowRendering = new VkPipelineRenderingCreateInfo
        { ColorAttachmentCount = 0, DepthAttachmentFormat = shadowDepthFormat };
        var shadowRaster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.BackBit,  
            FrontFace = VkFrontFace.Clockwise,
            LineWidth = 1f,
            DepthBiasEnable = true,
            DepthBiasConstantFactor = 0f,    
            DepthBiasSlopeFactor = 1.5f,      
        };
        _shadow = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &shadowRendering,
            StageCount = _shadowShaders.Count,
            Stages = _shadowShaders,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicState,
            RasterizationState = &shadowRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthTest,
            Layout = _layout,
        }, null);
        shadowRaster.CullMode = VkCullModeFlags.None;
        _shadowDouble = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &shadowRendering,
            StageCount = _shadowShaders.Count,
            Stages = _shadowShaders,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicState,
            RasterizationState = &shadowRaster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &depthTest,
            Layout = _layout,
        }, null);

        Logs.Render.Info($"Forward3D: CSM {ShadowMap.Cascades}×{Shadow.Resolution}², UBO {uboSize.Bytes} B, PCSS + normal offset");
    }

    public void Render(IReadOnlyList<DrawItem> items, Camera3D camera, float aspect, float3 lightDir)
    {
        int slot = _r.FrameIndex;
        var cmd = _r.CommandBuffer;
        var ld = Mat4.Norm(lightDir);

        Span<float> splits = stackalloc float[ShadowMap.Cascades + 1];
        splits[0] = camera.Near;
        splits[1] = MathF.Max(CascadeDistances.X, camera.Near * 1.01f);
        splits[2] = MathF.Max(CascadeDistances.Y, splits[1] * 1.01f);
        splits[3] = MathF.Max(CascadeDistances.Z, splits[2] * 1.01f);
        splits[4] = MathF.Max(CascadeDistances.W, splits[3] * 1.01f);
        float far = splits[4];

        var f = camera.Front;
        var right = Mat4.Norm(Mat4.Cross(new float3(0, 1, 0), f));
        var up = Mat4.Cross(f, right);
        float tanHalf = MathF.Tan(camera.FovY * 0.5f);
        var lightUp = MathF.Abs(Mat4.Dot(ld, new float3(0, 1, 0))) > 0.99f ? new float3(0, 0, 1) : new float3(0, 1, 0);

        Span<float4x4> lightVP = stackalloc float4x4[ShadowMap.Cascades];
        Span<float> texelWorld = stackalloc float[ShadowMap.Cascades];
        Span<float> depthRange = stackalloc float[ShadowMap.Cascades];
        Span<float> cascadeRadius = stackalloc float[ShadowMap.Cascades];

        for (int c = 0; c < ShadowMap.Cascades; c++)
        {
            float n = splits[c], fr = splits[c + 1];
            float nhh = tanHalf * n, nwh = nhh * aspect;
            float fhh = tanHalf * fr, fwh = fhh * aspect;
            var nc = new float3(camera.Position.X + f.X * n, camera.Position.Y + f.Y * n, camera.Position.Z + f.Z * n);
            var fc = new float3(camera.Position.X + f.X * fr, camera.Position.Y + f.Y * fr, camera.Position.Z + f.Z * fr);

            Span<float3> corners = stackalloc float3[8];
            int k = 0;
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    corners[k++] = new float3(nc.X + right.X * nwh * sx + up.X * nhh * sy, nc.Y + right.Y * nwh * sx + up.Y * nhh * sy, nc.Z + right.Z * nwh * sx + up.Z * nhh * sy);
                    corners[k++] = new float3(fc.X + right.X * fwh * sx + up.X * fhh * sy, fc.Y + right.Y * fwh * sx + up.Y * fhh * sy, fc.Z + right.Z * fwh * sx + up.Z * fhh * sy);
                }

            var center = new float3(0, 0, 0);
            foreach (var p in corners) center = new float3(center.X + p.X, center.Y + p.Y, center.Z + p.Z);
            center = new float3(center.X / 8, center.Y / 8, center.Z / 8);
            float radius = 0;
            foreach (var p in corners)
            {
                float dx = p.X - center.X, dy = p.Y - center.Y, dz = p.Z - center.Z;
                radius = MathF.Max(radius, MathF.Sqrt(dx * dx + dy * dy + dz * dz));
            }
            radius = MathF.Ceiling(MathF.Max(radius, 0.1f) * 4f) / 4f;

            var eyeL = new float3(center.X - ld.X * radius * 2, center.Y - ld.Y * radius * 2, center.Z - ld.Z * radius * 2);
            var view = Mat4.LookAt(eyeL, center, lightUp);
            float wpt = radius * 2f / Shadow.Resolution;
            view.M41 = MathF.Floor(view.M41 / wpt) * wpt;
            view.M42 = MathF.Floor(view.M42 / wpt) * wpt;
            float orthoNear = 0.05f, orthoFar = radius * 4f;
            lightVP[c] = view * Mat4.Ortho(-radius, radius, -radius, radius, orthoNear, orthoFar);
            texelWorld[c] = wpt;
            depthRange[c] = orthoFar - orthoNear;
            cascadeRadius[c] = radius;
        }

        FrameUbo* ubo = _uboMapped[slot];
        *ubo = new FrameUbo
        {
            ViewProj = camera.View * camera.Projection(aspect),
            LightVP0 = lightVP[0],
            LightVP1 = lightVP[1],
            LightVP2 = lightVP[2],
            LightVP3 = lightVP[3],
            CascadeSplits = new float4(splits[1], splits[2], splits[3], splits[4]),
            LightDir = new float4(ld.X, ld.Y, ld.Z, 0),
            LightColor = new float4(1f, 0.97f, 0.9f, SunIntensity),
            CameraPos = new float4(camera.Position.X, camera.Position.Y, camera.Position.Z, 1),
            Ambient = new float4(AmbientSky.X, AmbientSky.Y, AmbientSky.Z, DebugCascades ? 1f : 0f),
            ShadowParams = new float4(0, ShadowBiasTexels, far, ShadowsEnabled ? 1f : 0f),
            CascadeTexelWorld = new float4(texelWorld[0], texelWorld[1], texelWorld[2], texelWorld[3]),
            CascadeDepthRange = new float4(depthRange[0], depthRange[1], depthRange[2], depthRange[3]),
            ShadowTuning = new float4(LightSize, NormalOffsetTexels, MinKernelTexels, MaxPenumbraWorld),
            ShadowMisc = new float4(CascadeBlendFraction, ShadowFadeFraction, SearchRadiusTexels, 0),
            LightCounts = new float4(Math.Min(PointLights.Count, 8), AmbientGround.X, AmbientGround.Y, AmbientGround.Z),
        };

        float4* pp = &ubo->PointPosRange0;
        float4* pc = &ubo->PointColorInt0;
        for (int i = 0; i < 8; i++)
        {
            if (i < PointLights.Count)
            {
                var l = PointLights[i];
                pp[i] = new float4(l.Position.X, l.Position.Y, l.Position.Z, MathF.Max(l.Range, 0.01f));
                pc[i] = new float4(l.Color.X, l.Color.Y, l.Color.Z, l.Intensity);
            }
            else
            {
                pp[i] = default;
                pc[i] = default;
            }
        }

        if (ShadowsEnabled)
        {
            var bounds = System.Buffers.ArrayPool<(float3 Center, float Radius)>.Shared.Rent(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var t = item.Transform;
                var bc = item.Mesh.BoundsCenter;
                bounds[i] = (
                    new float3(
                        bc.X * t.M11 + bc.Y * t.M21 + bc.Z * t.M31 + t.M41,
                        bc.X * t.M12 + bc.Y * t.M22 + bc.Z * t.M32 + t.M42,
                        bc.X * t.M13 + bc.Y * t.M23 + bc.Z * t.M33 + t.M43),
                    item.Mesh.BoundsRadius * MathF.Max(
                        MathF.Max(RowLen(t.M11, t.M12, t.M13), RowLen(t.M21, t.M22, t.M23)),
                        RowLen(t.M31, t.M32, t.M33)));
            }

            Shadow.BeginAll(cmd, slot);
            cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [_frameSets[slot]], []);
            for (int c = 0; c < ShadowMap.Cascades; c++)
            {
                Shadow.BeginCascade(cmd, slot, c);
                var vp = lightVP[c];
                float invR = 1f / cascadeRadius[c];
                float invZ = 1f / depthRange[c];
                VkPipeline bound = default;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var m = item.Material;
                    if (!m.CastShadows) continue;

                    var (bc, br) = bounds[i];
                    float cx = bc.X * vp.M11 + bc.Y * vp.M21 + bc.Z * vp.M31 + vp.M41;
                    float cy = bc.X * vp.M12 + bc.Y * vp.M22 + bc.Z * vp.M32 + vp.M42;
                    float cz = bc.X * vp.M13 + bc.Y * vp.M23 + bc.Z * vp.M33 + vp.M43;
                    float mx = br * invR, mz = br * invZ;
                    if (cx < -1 - mx || cx > 1 + mx || cy < -1 - mx || cy > 1 + mx || cz < -mz || cz > 1 + mz)
                        continue;

                    var pipeline = m.DoubleSided ? _shadowDouble : _shadow;
                    if (!pipeline.Equals(bound))
                    {
                        cmd.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
                        bound = pipeline;
                    }
                    cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 1, [(m.Albedo ?? _white).Set], []);
                    var push = new Push
                    {
                        Model = item.Transform,
                        BaseColor = m.BaseColor,
                        Params = new float4(0, 0, c, m.AlphaCutoff),
                    };
                    cmd.PushConstants(_layout, VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit, ByteSize.Zero, push);
                    cmd.BindVertexBuffer(0, item.Mesh.VertexBuffer);
                    cmd.BindIndexBuffer(item.Mesh.IndexBuffer, ByteSize.Zero, VkIndexType.UInt32);
                    cmd.DrawIndexed(item.Mesh.IndexCount, 1, 0, 0, 0);
                }
                ShadowMap.EndCascade(cmd);
            }
            Shadow.EndAll(cmd, slot);
            System.Buffers.ArrayPool<(float3 Center, float Radius)>.Shared.Return(bounds);
        }

        if (_hdr is not null) _hdr.BeginScene(new float4(0.02f, 0.03f, 0.05f, 1f));
        else _r.BeginRender(new float4(0.07f, 0.09f, 0.13f, 1f));

        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [_frameSets[slot]], []);
        VkPipeline mainBound = default;
        foreach (var item in items)
        {
            var m = item.Material;
            var pipeline = m.DoubleSided ? _mainDouble : _main;
            if (!pipeline.Equals(mainBound))
            {
                cmd.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
                mainBound = pipeline;
            }
            cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 1, [(m.Albedo ?? _white).Set], []);
            var push = new Push
            {
                Model = item.Transform,
                BaseColor = m.BaseColor,
                Params = new float4(m.Metallic, Math.Clamp(m.Roughness, 0.04f, 1f), 0, m.AlphaCutoff),
                Emissive = new float4(
                    m.EmissiveColor.X * m.Emissive,
                    m.EmissiveColor.Y * m.Emissive,
                    m.EmissiveColor.Z * m.Emissive, 0),
            };
            cmd.PushConstants(_layout, VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit, ByteSize.Zero, push);
            cmd.BindVertexBuffer(0, item.Mesh.VertexBuffer);
            cmd.BindIndexBuffer(item.Mesh.IndexBuffer, ByteSize.Zero, VkIndexType.UInt32);
            cmd.DrawIndexed(item.Mesh.IndexCount, 1, 0, 0, 0);
        }

        if (_hdr is not null) _hdr.EndScene();
        else _r.EndColorPass();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _device.WaitIdle();
        if (!_main.IsNull()) _device.DestroyPipeline(_main, null);
        if (!_mainDouble.IsNull()) _device.DestroyPipeline(_mainDouble, null);
        if (!_shadow.IsNull()) _device.DestroyPipeline(_shadow, null);
        if (!_shadowDouble.IsNull()) _device.DestroyPipeline(_shadowDouble, null);
        _device.DestroyPipelineLayout(_layout, null);
        _mainShaders.Dispose();
        _shadowShaders.Dispose();
        for (int i = 0; i < _uboBuffers.Length; i++)
            _r.Allocator.DestroyBuffer(_uboBuffers[i], _uboAllocs[i]);
        _device.DestroyDescriptorPool(_framePool, null);
        _device.DestroyDescriptorSetLayout(_frameSetLayout, null);
        _white.Dispose();
        Shadow.Dispose();
    }
}