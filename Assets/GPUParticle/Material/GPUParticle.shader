Shader "Custom/GPUParticle"
{
    Properties
    {
        _Color("Particle Color", Color) = (1, 0.5, 0.1, 1)
        _Size("Particle Size", Float) = 0.08
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
        }

        Pass
        {
            Blend SrcAlpha One
            ZWrite Off
            ZTest LEqual
            Cull Off

            HLSLPROGRAM

            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            #define UNITY_INDIRECT_DRAW_ARGS IndirectDrawIndexedArgs
            #include "UnityIndirect.cginc"

            struct Particle
            {
                float4 positionAge;
                float4 velocityLife;
                float4 color;
            };

            StructuredBuffer<Particle> _Particles;
            StructuredBuffer<uint> _VisibleList;

            CBUFFER_START(UnityPerMaterial)
                float4 _Color;
                float _Size;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                uint svInstanceID : SV_InstanceID;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float alpha : TEXCOORD1;
                float4 color : COLOR0;
            };

            Varyings vert(Attributes input)
            {
                InitIndirectDrawArgs(0);
                Varyings output;

                // 根据 Instance ID 获取实际粒子索引
                uint instanceID = GetIndirectInstanceID(input.svInstanceID);
                uint particleIndex = _VisibleList[instanceID];

                Particle p = _Particles[particleIndex];

                // 归一化生命周期
                float life01 = saturate(
                    p.positionAge.w / p.velocityLife.w
                );

                // 随生命周期逐渐缩小
                float size = _Size * lerp(
                    1.0, 0.2, life01
                );

                // 将粒子中心转换到 View Space
                float3 positionVS =
                    TransformWorldToView(p.positionAge.xyz);

                // 在 View Space 中展开 Quad
                positionVS.xy += input.positionOS.xy * size;

                // 转换到 Clip Space
                output.positionCS = mul(
                    UNITY_MATRIX_P,
                    float4(positionVS, 1.0)
                );

                output.uv = input.uv;
                output.alpha = 1.0 - life01;

                output.color = p.color;

                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float2 uv = input.uv * 2.0 - 1.0;

                // 生成一个柔和的圆形粒子
                float alpha = saturate(
                    1.0 - dot(uv, uv)
                );

                alpha *= alpha;
                alpha *= input.alpha;

                return input.color * half4(
                    _Color.rgb,
                    _Color.a * alpha
                );
            }

            ENDHLSL
        }
    }
}