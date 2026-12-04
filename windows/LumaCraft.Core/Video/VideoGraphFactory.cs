using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Workflow;

namespace LumaCraft.Core.Video;

/// <summary>把调色阶段计划转换为视频处理器可用的线性工作流图。</summary>
public static class VideoGraphFactory
{
    /// <summary>按顺序连接 stages；load/save 由视频处理器跳过，只作为链路端点。</summary>
    public static WorkflowGraph FromStages(
        IReadOnlyList<GradeWorkflowStage> stages,
        NodeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(registry);
        if (stages.Count == 0)
        {
            throw new VideoProcessingException("调色工作流没有阶段。");
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("name", "视频调色");
            writer.WriteStartArray("nodes");
            for (int index = 0; index < stages.Count; index++)
            {
                GradeWorkflowStage stage = stages[index];
                writer.WriteStartObject();
                writer.WriteString("id", $"stage{index}");
                writer.WriteString("type", stage.Type);
                writer.WriteStartObject("params");
                foreach (KeyValuePair<string, JsonElement> pair in stage.Parameters)
                {
                    writer.WritePropertyName(pair.Key);
                    pair.Value.WriteTo(writer);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("edges");
            for (int index = 0; index + 1 < stages.Count; index++)
            {
                writer.WriteStartArray();
                writer.WriteStringValue($"stage{index}");
                writer.WriteStringValue($"stage{index + 1}");
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        string json = Encoding.UTF8.GetString(stream.ToArray());
        return WorkflowGraph.FromJson(json, registry);
    }
}
