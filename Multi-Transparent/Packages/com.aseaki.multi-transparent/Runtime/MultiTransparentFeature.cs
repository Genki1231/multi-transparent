using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace MultiTransparent
{
    /// <summary>
    /// Renders selected transparent objects before a sequence of transparent layers.
    /// Each transparent layer samples a snapshot containing every previously rendered layer.
    /// </summary>
    public class MultiTransparentFeature : ScriptableRendererFeature
    {
        [System.Serializable]
        public class Settings
        {
            [Tooltip("Transparent objects rendered before transparent layers. Exclude this layer from the renderer's Transparent Layer Mask.")]
            public LayerMask preTransparentLayer = 0;

            [Tooltip("Lowest Render Queue rendered before transparent layers.")]
            public int preTransparentQueueMin = 2501;

            [Tooltip("Highest Render Queue rendered before transparent layers.")]
            public int preTransparentQueueMax = 2897;

            [Tooltip("Enable only when a pre-transparent material uses ZWrite On.")]
            public bool preTransparentWritesDepth = false;

            [Tooltip("Dedicated layer containing transparent objects. Exclude this layer from the renderer's Transparent Layer Mask.")]
            public LayerMask transparentLayer = 0;

            [Tooltip("Injection point. BeforeRenderingTransparents lets URP render later transparent objects afterward.")]
            public RenderPassEvent injectionPoint = RenderPassEvent.BeforeRenderingTransparents;

            [Tooltip("Exact Render Queue values for transparent layers, ordered from back to front.")]
            public int[] layerQueues = { 2898, 2899, 2900 };

            [Tooltip("LightMode tags used by transparent shader passes.")]
            public string[] shaderTags = { "UniversalForward", "SRPDefaultUnlit" };

            [Tooltip("Enable only when transparent materials use ZWrite On.")]
            public bool layersWriteDepth = false;

            [Range(0.25f, 1f)]
            [Tooltip("Resolution scale of transparent snapshots. 0.5 uses one quarter of the full-resolution pixel count.")]
            public float backgroundScale = 0.5f;
        }

        public Settings settings = new Settings();

        private MultiTransparentPass m_Pass;

        public override void Create()
        {
            m_Pass = new MultiTransparentPass(settings)
            {
                renderPassEvent = settings.injectionPoint
            };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            CameraType cameraType = renderingData.cameraData.cameraType;
            if (cameraType != CameraType.Game && cameraType != CameraType.SceneView)
                return;

            if (m_Pass == null || !m_Pass.IsValid)
                return;

            renderer.EnqueuePass(m_Pass);
        }

        private sealed class MultiTransparentPass : ScriptableRenderPass
        {
            private const string PreTransparentPassName = "Draw Pre-Transparent Transparencies";
            private const string InitialGrabTextureName = "_TransparentGrabInitial";
            private const string InitialGrabPassName = "Grab Initial Transparent Background";

            private static readonly int BackgroundTextureId = Shader.PropertyToID("_TransparentBackground");
            private static readonly Vector4 FullscreenScaleBias = new Vector4(1f, 1f, 0f, 0f);

            private static readonly List<ShaderTagId> TransparentShaderTags = new List<ShaderTagId>
            {
                new ShaderTagId("UniversalForward"),
                new ShaderTagId("UniversalForwardOnly"),
                new ShaderTagId("SRPDefaultUnlit")
            };

            private readonly LayerMask m_PreTransparentLayer;
            private readonly int m_PreTransparentQueueMin;
            private readonly int m_PreTransparentQueueMax;
            private readonly bool m_PreTransparentWritesDepth;
            private readonly LayerMask m_TransparentLayer;
            private readonly bool m_LayersWriteDepth;
            private readonly float m_BackgroundScale;
            private readonly int[] m_LayerQueues;
            private readonly List<ShaderTagId> m_TransparentShaderTags;
            private readonly string[] m_DrawPassNames;
            private readonly string[] m_GrabTextureNames;
            private readonly string[] m_GrabPassNames;

            public bool IsValid =>
                m_LayerQueues.Length > 0 &&
                m_TransparentLayer.value != 0 &&
                m_TransparentShaderTags.Count > 0;

            public MultiTransparentPass(Settings settings)
            {
                m_PreTransparentLayer = settings.preTransparentLayer;
                m_PreTransparentQueueMin = Mathf.Clamp(settings.preTransparentQueueMin, 2501, 5000);
                m_PreTransparentQueueMax = Mathf.Clamp(settings.preTransparentQueueMax, 2501, 5000);
                m_PreTransparentWritesDepth = settings.preTransparentWritesDepth;
                m_TransparentLayer = settings.transparentLayer;
                m_LayersWriteDepth = settings.layersWriteDepth;
                m_BackgroundScale = Mathf.Clamp(settings.backgroundScale, 0.25f, 1f);

                int queueCount = settings.layerQueues?.Length ?? 0;
                m_LayerQueues = new int[queueCount];
                m_DrawPassNames = new string[queueCount];
                m_GrabTextureNames = new string[Mathf.Max(0, queueCount - 1)];
                m_GrabPassNames = new string[Mathf.Max(0, queueCount - 1)];

                for (int i = 0; i < queueCount; i++)
                {
                    int queue = settings.layerQueues[i];
                    m_LayerQueues[i] = queue;
                    m_DrawPassNames[i] = $"Draw Transparent Q{queue}";

                    if (i < queueCount - 1)
                    {
                        m_GrabTextureNames[i] = $"_TransparentGrab{i}";
                        m_GrabPassNames[i] = $"Grab Transparent Background {i}";
                    }
                }

                int shaderTagCount = settings.shaderTags?.Length ?? 0;
                m_TransparentShaderTags = new List<ShaderTagId>(shaderTagCount);
                for (int i = 0; i < shaderTagCount; i++)
                {
                    string shaderTag = settings.shaderTags[i];
                    if (!string.IsNullOrEmpty(shaderTag))
                        m_TransparentShaderTags.Add(new ShaderTagId(shaderTag));
                }

                // The camera color must be sampleable when snapshots are created.
                requiresIntermediateTexture = true;
            }

            private sealed class DrawData
            {
                public RendererListHandle rendererList;
            }

            private sealed class CopyData
            {
                public TextureHandle source;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalRenderingData renderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();

                TextureHandle color = resourceData.activeColorTexture;
                TextureHandle depth = resourceData.activeDepthTexture;

                DrawPreTransparentTransparencies(
                    renderGraph,
                    color,
                    depth,
                    renderingData,
                    cameraData,
                    lightData);

                GrabAndBind(
                    renderGraph,
                    color,
                    cameraData,
                    InitialGrabTextureName,
                    InitialGrabPassName);

                for (int i = 0; i < m_LayerQueues.Length; i++)
                {
                    DrawTransparentLayer(
                        renderGraph,
                        color,
                        depth,
                        renderingData,
                        cameraData,
                        lightData,
                        m_LayerQueues[i],
                        m_DrawPassNames[i]);

                    if (i < m_LayerQueues.Length - 1)
                    {
                        GrabAndBind(
                            renderGraph,
                            color,
                            cameraData,
                            m_GrabTextureNames[i],
                            m_GrabPassNames[i]);
                    }
                }
            }

            private void DrawPreTransparentTransparencies(
                RenderGraph renderGraph,
                TextureHandle color,
                TextureHandle depth,
                UniversalRenderingData renderingData,
                UniversalCameraData cameraData,
                UniversalLightData lightData)
            {
                if (m_PreTransparentLayer.value == 0 || m_PreTransparentQueueMin > m_PreTransparentQueueMax)
                    return;

                using (IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass<DrawData>(
                           PreTransparentPassName,
                           out DrawData passData))
                {
                    DrawingSettings drawingSettings = RenderingUtils.CreateDrawingSettings(
                        TransparentShaderTags,
                        renderingData,
                        cameraData,
                        lightData,
                        SortingCriteria.CommonTransparent);

                    FilteringSettings filteringSettings = new FilteringSettings(
                        new RenderQueueRange(m_PreTransparentQueueMin, m_PreTransparentQueueMax),
                        m_PreTransparentLayer);

                    RendererListParams rendererListParams = new RendererListParams(
                        renderingData.cullResults,
                        drawingSettings,
                        filteringSettings);

                    passData.rendererList = renderGraph.CreateRendererList(rendererListParams);

                    builder.UseRendererList(passData.rendererList);
                    builder.UseAllGlobalTextures(true);
                    builder.SetRenderAttachment(color, 0, AccessFlags.Write);
                    builder.SetRenderAttachmentDepth(
                        depth,
                        m_PreTransparentWritesDepth ? AccessFlags.ReadWrite : AccessFlags.Read);

                    builder.SetRenderFunc(static (DrawData data, RasterGraphContext context) =>
                    {
                        context.cmd.DrawRendererList(data.rendererList);
                    });
                }
            }

            private void DrawTransparentLayer(
                RenderGraph renderGraph,
                TextureHandle color,
                TextureHandle depth,
                UniversalRenderingData renderingData,
                UniversalCameraData cameraData,
                UniversalLightData lightData,
                int queue,
                string passName)
            {
                using (IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass<DrawData>(
                           passName,
                           out DrawData passData))
                {
                    DrawingSettings drawingSettings = RenderingUtils.CreateDrawingSettings(
                        m_TransparentShaderTags,
                        renderingData,
                        cameraData,
                        lightData,
                        SortingCriteria.CommonTransparent);

                    FilteringSettings filteringSettings = new FilteringSettings(
                        new RenderQueueRange(queue, queue),
                        m_TransparentLayer);

                    RendererListParams rendererListParams = new RendererListParams(
                        renderingData.cullResults,
                        drawingSettings,
                        filteringSettings);

                    passData.rendererList = renderGraph.CreateRendererList(rendererListParams);

                    builder.UseRendererList(passData.rendererList);
                    builder.UseAllGlobalTextures(true);
                    builder.SetRenderAttachment(color, 0, AccessFlags.Write);
                    builder.SetRenderAttachmentDepth(
                        depth,
                        m_LayersWriteDepth ? AccessFlags.ReadWrite : AccessFlags.Read);

                    builder.SetRenderFunc(static (DrawData data, RasterGraphContext context) =>
                    {
                        context.cmd.DrawRendererList(data.rendererList);
                    });
                }
            }

            private void GrabAndBind(
                RenderGraph renderGraph,
                TextureHandle source,
                UniversalCameraData cameraData,
                string textureName,
                string passName)
            {
                RenderTextureDescriptor descriptor = cameraData.cameraTargetDescriptor;
                descriptor.width = Mathf.Max(1, Mathf.RoundToInt(descriptor.width * m_BackgroundScale));
                descriptor.height = Mathf.Max(1, Mathf.RoundToInt(descriptor.height * m_BackgroundScale));
                descriptor.msaaSamples = 1;
                descriptor.depthBufferBits = 0;
                descriptor.depthStencilFormat = GraphicsFormat.None;

                TextureHandle destination = UniversalRenderer.CreateRenderGraphTexture(
                    renderGraph,
                    descriptor,
                    textureName,
                    false,
                    FilterMode.Bilinear);

                using (IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass<CopyData>(
                           passName,
                           out CopyData passData))
                {
                    passData.source = source;

                    builder.UseTexture(source, AccessFlags.Read);
                    builder.SetRenderAttachment(destination, 0, AccessFlags.WriteAll);
                    builder.SetGlobalTextureAfterPass(destination, BackgroundTextureId);

                    builder.SetRenderFunc(static (CopyData data, RasterGraphContext context) =>
                    {
                        RTHandle source = data.source;
                        Vector2 viewportScale = source.useScaling
                            ? new Vector2(
                                source.rtHandleProperties.rtHandleScale.x,
                                source.rtHandleProperties.rtHandleScale.y)
                            : Vector2.one;

                        Vector4 scaleBias = FullscreenScaleBias;
                        scaleBias.x = viewportScale.x;
                        scaleBias.y = viewportScale.y;
                        Blitter.BlitTexture(context.cmd, source, scaleBias, 0, false);
                    });
                }
            }
        }
    }
}
