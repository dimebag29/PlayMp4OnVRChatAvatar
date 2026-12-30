Shader "Unlit/VQVideo"
{
    Properties
    {
        _LightMinLimit ("明るさの下限", Range(0, 1)) = 0.05
        _LightMaxLimit ("明るさの上限", Range(0, 10)) = 1
        [NoScaleOffset] _IndexAtlas0 ("Index Atlas 0", 2D) = "black" {}
        [NoScaleOffset] _IndexAtlas1 ("Index Atlas 1", 2D) = "black" {}
        [NoScaleOffset] _IndexAtlas2 ("Index Atlas 2", 2D) = "black" {}
        [NoScaleOffset] _IndexAtlas3 ("Index Atlas 3", 2D) = "black" {}
        [NoScaleOffset] _Codebook0 ("VQ Codebook Group 0", 2DArray) = "" {}
        [NoScaleOffset] _Codebook1 ("VQ Codebook Group 1", 2DArray) = "" {}
        [NoScaleOffset] _Codebook2 ("VQ Codebook Group 2", 2DArray) = "" {}
        [NoScaleOffset] _Codebook3 ("VQ Codebook Group 3", 2DArray) = "" {}
        _FrameRate ("Frame Rate", Float) = 30
        _FrameCount ("Frame Count", Float) = 1
        _GridSize ("Block Grid Size", Vector) = (120,216,0,0)
        _AtlasColumns ("Frames Per Atlas Row", Float) = 1
        _FramesPerAtlas ("Frames Per Atlas", Float) = 1
        _AtlasSize ("Index Atlas Size", Vector) = (120,216,0,0)
        _PlaneColumns ("Stage Planes X", Float) = 1
        _PlaneRows ("Stage Planes Y", Float) = 1
        _StageCount ("RVQ Stage Count", Float) = 4
        _StageScale1 ("Stage 1 Scale", Vector) = (0,0,0,0)
        _StageScale2 ("Stage 2 Scale", Vector) = (0,0,0,0)
        _StageScale3 ("Stage 3 Scale", Vector) = (0,0,0,0)
        _StageScale4 ("Stage 4 Scale", Vector) = (0,0,0,0)
        _StageScale5 ("Stage 5 Scale", Vector) = (0,0,0,0)
        _StageScale6 ("Stage 6 Scale", Vector) = (0,0,0,0)
        _StageScale7 ("Stage 7 Scale", Vector) = (0,0,0,0)
        _StageScale8 ("Stage 8 Scale", Vector) = (0,0,0,0)
        _StageScale9 ("Stage 9 Scale", Vector) = (0,0,0,0)
        _StageScale10 ("Stage 10 Scale", Vector) = (0,0,0,0)
        _StageScale11 ("Stage 11 Scale", Vector) = (0,0,0,0)
        _StageScale12 ("Stage 12 Scale", Vector) = (0,0,0,0)
        _StageScale13 ("Stage 13 Scale", Vector) = (0,0,0,0)
        _StageScale14 ("Stage 14 Scale", Vector) = (0,0,0,0)
        _StageScale15 ("Stage 15 Scale", Vector) = (0,0,0,0)
        _PlaybackSpeed ("Playback Speed", Float) = 1
        _StartFrame ("Start Frame", Float) = 0
        _VQPlaybackTime ("Animator Playback Time (Seconds)", Float) = 0
        [Toggle] _UseExternalPlaybackTime ("Use Animator Playback Time", Float) = 0
        [Toggle] _FlipY ("Flip Vertical", Float) = 0
    }

    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Cull Back
        ZWrite On
        ZTest LEqual

        Pass
        {
            Tags { "LightMode" = "ForwardBase" }

            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fwdbase
            #pragma skip_variants SHADOWS_SCREEN SHADOWS_DEPTH SHADOWS_CUBE SHADOWS_SOFT
            #include "UnityCG.cginc"
            #include "Lighting.cginc"

            sampler2D _IndexAtlas0;
            sampler2D _IndexAtlas1;
            sampler2D _IndexAtlas2;
            sampler2D _IndexAtlas3;
            UNITY_DECLARE_TEX2DARRAY(_Codebook0);
            UNITY_DECLARE_TEX2DARRAY(_Codebook1);
            UNITY_DECLARE_TEX2DARRAY(_Codebook2);
            UNITY_DECLARE_TEX2DARRAY(_Codebook3);

            float _FrameRate;
            float _FrameCount;
            float4 _GridSize;
            float _AtlasColumns;
            float _FramesPerAtlas;
            float4 _AtlasSize;
            float _PlaneColumns;
            float _PlaneRows;
            float _StageCount;
            float4 _StageScale1;
            float4 _StageScale2;
            float4 _StageScale3;
            float4 _StageScale4;
            float4 _StageScale5;
            float4 _StageScale6;
            float4 _StageScale7;
            float4 _StageScale8;
            float4 _StageScale9;
            float4 _StageScale10;
            float4 _StageScale11;
            float4 _StageScale12;
            float4 _StageScale13;
            float4 _StageScale14;
            float4 _StageScale15;
            float _PlaybackSpeed;
            float _StartFrame;
            float _VQPlaybackTime;
            float _UseExternalPlaybackTime;
            float _FlipY;
            float _LightMinLimit;
            float _LightMaxLimit;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float3 worldPos : TEXCOORD2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.normalWS = UnityObjectToWorldNormal(v.normal);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            // Match lilToon's default light limits (0.05–1.0) while using
            // Unity's SH ambient lighting and a Lambert diffuse main light.
            // No shadow attenuation is applied in this shader.
            float3 CalculateLighting(float3 normalWS, float3 worldPos)
            {
                normalWS = normalize(normalWS);
                float3 ambient = max(ShadeSH9(float4(normalWS, 1.0)), 0.0);

                float3 lightVector = UnityWorldSpaceLightDir(worldPos);
                float lightLengthSq = max(dot(lightVector, lightVector), 0.000001);
                float3 lightDirection = lightVector * rsqrt(lightLengthSq);
                float diffuse = saturate(dot(normalWS, lightDirection));
                float3 direct = _LightColor0.rgb * diffuse;

                float minimum = max(_LightMinLimit, 0.0);
                float maximum = max(_LightMaxLimit, minimum);
                return min(max(ambient + direct, minimum.xxx), maximum.xxx);
            }

            // Keep all atlas addressing in integer texel coordinates until the
            // final normalized sample. This avoids fractional tile coordinates
            // accumulating when a frame is selected near a playback boundary.
            float4 ReadIndex(int2 baseBlock, int groupIndex, int atlasIndex)
            {
                int2 grid;
                grid.x = max((int)round(_GridSize.x), 1);
                grid.y = max((int)round(_GridSize.y), 1);
                int2 planeOffset = int2(groupIndex % 2, groupIndex / 2) * grid;
                int2 atlasPixel = baseBlock + planeOffset;
                float2 indexUV = (float2(atlasPixel) + 0.5) / _AtlasSize.xy;
                float4 value;
                if (atlasIndex == 0) value = tex2Dlod(_IndexAtlas0, float4(indexUV, 0, 0));
                else if (atlasIndex == 1) value = tex2Dlod(_IndexAtlas1, float4(indexUV, 0, 0));
                else if (atlasIndex == 2) value = tex2Dlod(_IndexAtlas2, float4(indexUV, 0, 0));
                else value = tex2Dlod(_IndexAtlas3, float4(indexUV, 0, 0));
                return floor(value * 255.0 + 0.5);
            }

            float3 DecodeResidual(float3 encoded, float3 scale)
            {
                return ((encoded * 255.0 - 128.0) / 127.0) * scale;
            }

            float3 SampleBook0(float2 uv, float sliceIndex)
            {
                sliceIndex = floor(sliceIndex + 0.5);
                return UNITY_SAMPLE_TEX2DARRAY_LOD(_Codebook0, float3(uv, sliceIndex), 0).rgb;
            }
            float3 SampleBook1(float2 uv, float sliceIndex)
            {
                sliceIndex = floor(sliceIndex + 0.5);
                return UNITY_SAMPLE_TEX2DARRAY_LOD(_Codebook1, float3(uv, sliceIndex), 0).rgb;
            }
            float3 SampleBook2(float2 uv, float sliceIndex)
            {
                sliceIndex = floor(sliceIndex + 0.5);
                return UNITY_SAMPLE_TEX2DARRAY_LOD(_Codebook2, float3(uv, sliceIndex), 0).rgb;
            }
            float3 SampleBook3(float2 uv, float sliceIndex)
            {
                sliceIndex = floor(sliceIndex + 0.5);
                return UNITY_SAMPLE_TEX2DARRAY_LOD(_Codebook3, float3(uv, sliceIndex), 0).rgb;
            }

            float4 frag(v2f i) : SV_Target
            {
                float2 uv = saturate(i.uv);
                if (_FlipY > 0.5) uv.y = 1.0 - uv.y;

                // Wrap the clock in seconds before multiplying by FPS. The old
                // calculation multiplied the ever-growing Unity clock first,
                // which gradually loses sub-frame precision during long sessions.
                int safeFrameCount = max((int)round(_FrameCount), 1);
                float safeFrameRate = max(_FrameRate, 0.000001);
                float loopDuration = (float)safeFrameCount / safeFrameRate;
                float clockTime = (_UseExternalPlaybackTime > 0.5)
                    ? _VQPlaybackTime
                    : (_Time.y * max(_PlaybackSpeed, 0.0));
                float playbackTime = fmod(max(clockTime, 0.0), loopDuration);
                int frameNumber = (int)floor(playbackTime * safeFrameRate + _StartFrame + 0.0001);
                int frameIndex = frameNumber % safeFrameCount;
                if (frameIndex < 0) frameIndex += safeFrameCount;

                // Integer frame/tile/block coordinates keep each frame inside
                // its own atlas tile and avoid float rounding at row transitions.
                int framesPerAtlas = max((int)round(_FramesPerAtlas), 1);
                int atlasIndex = frameIndex / framesPerAtlas;
                int localFrame = frameIndex - atlasIndex * framesPerAtlas;
                int atlasColumns = max((int)round(_AtlasColumns), 1);
                int tileX = localFrame % atlasColumns;
                int tileY = localFrame / atlasColumns;

                int2 grid;
                grid.x = max((int)round(_GridSize.x), 1);
                grid.y = max((int)round(_GridSize.y), 1);
                int2 blockCoord = min((int2)floor(uv * (float2)grid), grid - 1);
                float2 localUV = frac(uv * (float2)grid);
                int planeColumns = max((int)round(_PlaneColumns), 1);
                int planeRows = max((int)round(_PlaneRows), 1);
                int tileWidth = grid.x * planeColumns;
                int tileHeight = grid.y * planeRows;
                int2 baseBlock = int2(tileX * tileWidth, tileY * tileHeight) + blockCoord;

                float3 color = 0.0;
                float4 ids0 = ReadIndex(baseBlock, 0, atlasIndex);
                color = SampleBook0(localUV, ids0.r);
                color += DecodeResidual(SampleBook0(localUV, 256.0 + ids0.g), _StageScale1.rgb);
                color += DecodeResidual(SampleBook0(localUV, 512.0 + ids0.b), _StageScale2.rgb);
                color += DecodeResidual(SampleBook0(localUV, 768.0 + ids0.a), _StageScale3.rgb);
                if (_StageCount > 4.0)
                {
                    float4 ids1 = ReadIndex(baseBlock, 1, atlasIndex);
                    color += DecodeResidual(SampleBook1(localUV, 0.0 + ids1.r), _StageScale4.rgb);
                    color += DecodeResidual(SampleBook1(localUV, 256.0 + ids1.g), _StageScale5.rgb);
                    color += DecodeResidual(SampleBook1(localUV, 512.0 + ids1.b), _StageScale6.rgb);
                    color += DecodeResidual(SampleBook1(localUV, 768.0 + ids1.a), _StageScale7.rgb);
                }
                if (_StageCount > 8.0)
                {
                    float4 ids2 = ReadIndex(baseBlock, 2, atlasIndex);
                    color += DecodeResidual(SampleBook2(localUV, 0.0 + ids2.r), _StageScale8.rgb);
                    color += DecodeResidual(SampleBook2(localUV, 256.0 + ids2.g), _StageScale9.rgb);
                    color += DecodeResidual(SampleBook2(localUV, 512.0 + ids2.b), _StageScale10.rgb);
                    color += DecodeResidual(SampleBook2(localUV, 768.0 + ids2.a), _StageScale11.rgb);
                }
                if (_StageCount > 12.0)
                {
                    float4 ids3 = ReadIndex(baseBlock, 3, atlasIndex);
                    color += DecodeResidual(SampleBook3(localUV, 0.0 + ids3.r), _StageScale12.rgb);
                    color += DecodeResidual(SampleBook3(localUV, 256.0 + ids3.g), _StageScale13.rgb);
                    color += DecodeResidual(SampleBook3(localUV, 512.0 + ids3.b), _StageScale14.rgb);
                    color += DecodeResidual(SampleBook3(localUV, 768.0 + ids3.a), _StageScale15.rgb);
                }
                color = saturate(color);
                color *= CalculateLighting(i.normalWS, i.worldPos);
                #ifdef UNITY_COLORSPACE_GAMMA
                    color = LinearToGammaSpace(color);
                #endif
                return float4(color, 1.0);
            }
            ENDCG
        }
    }
    FallBack Off
}
