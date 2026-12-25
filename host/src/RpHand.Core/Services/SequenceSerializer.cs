using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace RpHand.Core.Services;

public static class SequenceSerializer
{
    private sealed class SequencePayloadDto
    {
        [JsonPropertyName("schema_version")]
        [YamlMember(Alias = "schema_version")]
        public int SchemaVersion { get; set; } = 1;

        [JsonPropertyName("hand_model")]
        [YamlMember(Alias = "hand_model")]
        public string HandModel { get; set; } = "DH116S";

        [JsonPropertyName("steps")]
        [YamlMember(Alias = "steps")]
        public List<SequenceStepDto>? Steps { get; set; }
    }

    private sealed class SequenceStepDto
    {
        [JsonPropertyName("name")]
        [YamlMember(Alias = "name")]
        public string? Name { get; set; }

        [JsonPropertyName("positions")]
        [YamlMember(Alias = "positions")]
        public List<int>? Positions { get; set; }

        [JsonPropertyName("speed")]
        [YamlMember(Alias = "speed")]
        public int? Speed { get; set; }

        [JsonPropertyName("current_limit")]
        [YamlMember(Alias = "current_limit")]
        public int? CurrentLimit { get; set; }

        [JsonPropertyName("delay_ms")]
        [YamlMember(Alias = "delay_ms")]
        public int? DelayMs { get; set; }

        [JsonPropertyName("wait_reached")]
        [YamlMember(Alias = "wait_reached")]
        public bool? WaitReached { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ISerializer YamlOut = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    private static readonly IDeserializer YamlIn = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static string Serialize(IEnumerable<SequenceStep> steps, string format = "yaml")
    {
        var payload = new SequencePayloadDto
        {
            SchemaVersion = 1,
            HandModel = "DH116S",
            Steps = steps.Select(s =>
            {
                var n = s.Normalized();
                return new SequenceStepDto
                {
                    Name = n.Name,
                    Positions = [.. n.Positions],
                    Speed = n.Speed,
                    CurrentLimit = n.CurrentLimit,
                    DelayMs = n.DelayMs,
                    WaitReached = n.WaitReached,
                };
            }).ToList(),
        };

        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(payload, JsonOptions);

        return YamlOut.Serialize(payload);
    }

    public static List<SequenceStep> Deserialize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("序列文件缺少有效的 steps 列表。");

        SequencePayloadDto? payload;
        string trimmed = text.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            payload = JsonSerializer.Deserialize<SequencePayloadDto>(text);
        }
        else
        {
            payload = YamlIn.Deserialize<SequencePayloadDto>(text);
        }

        if (payload?.Steps is null)
            throw new FormatException("序列文件缺少有效的 steps 列表。");

        var result = new List<SequenceStep>(payload.Steps.Count);
        for (int i = 0; i < payload.Steps.Count; i++)
        {
            var item = payload.Steps[i];
            if (item?.Positions is null)
                throw new FormatException($"第 {i + 1} 步格式无效（缺少 positions 数组）。");

            var step = new SequenceStep
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? $"步骤 {i + 1}" : item.Name,
                Positions = item.Positions.ToArray(),
                Speed = item.Speed ?? HandConstants.DefaultSpeed,
                CurrentLimit = item.CurrentLimit ?? HandConstants.DefaultCurrentLimit,
                DelayMs = item.DelayMs ?? 400,
                WaitReached = item.WaitReached ?? true,
            }.Normalized();
            result.Add(step);
        }
        return result;
    }
}
