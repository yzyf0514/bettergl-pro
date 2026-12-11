// 云端 AI 服务：自定义供应商 API（endpoint/key/model），低频宏观决策。
// 采用 OpenAI 兼容 Vision Chat：发送截图 base64 + 系统提示词，AI 返回动作指令。
// 每次调用 1~5 秒，token 消耗 = 截图视觉 token + 文本输出，建议模型选小模型。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Core.AiCloud
{
    /// <summary>云端 AI 供应商配置（用户可自定义 endpoint/apiKey/model）。</summary>
    public sealed class AiProviderConfig
    {
        public string ProviderName { get; set; } = "自定义";
        public string Endpoint { get; set; } = "https://api.openai.com/v1/chat/completions";
        public string ApiKey { get; set; } = "";
        public string Model { get; set; } = "gpt-4o-mini";
        public string SystemPrompt { get; set; } = "";

        public bool IsValid => !string.IsNullOrWhiteSpace(Endpoint)
                           && !string.IsNullOrWhiteSpace(ApiKey)
                           && !string.IsNullOrWhiteSpace(Model);
    }

    /// <summary>
    /// 云端 AI 问 AI 要一个动作。返回 JSON：{"action":"click","x":100,"y":200}
    /// 或 {"action":"wait","duration":1000}。AI 只负责宏观决策，按键识别由本地模板匹配完成。
    /// </summary>
    public sealed class CloudAiService : IDisposable
    {
        private readonly HttpClient _http;
        private readonly AiProviderConfig _config;
        private bool _disposed;

        public CloudAiService(AiProviderConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(30);
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", _config.ApiKey);
        }

        /// <summary>
        /// 让 AI 看一张截图，返回下一个宏观动作。
        /// screenshot: 游戏窗口截图（BGR Mat 转 byte[]）
        /// history: 之前的动作历史（帮助 AI 保持上下文，避免重复）
        /// </summary>
        public async Task<AiAction> DecideAsync(byte[] screenshot, string history, CancellationToken ct = default)
        {
            if (!_config.IsValid)
                throw new InvalidOperationException("AI 供应商配置不完整（endpoint/apiKey/model）");

            var prompt = BuildPrompt(history);

            var payload = new JsonObject
            {
                ["model"] = _config.Model,
                ["messages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = _config.SystemPrompt,
                    },
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = prompt,
                            },
                            new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject
                                {
                                    ["url"] = $"data:image/png;base64,{Convert.ToBase64String(screenshot)}",
                                },
                            },
                        },
                    },
                },
                ["temperature"] = 0.2,
         ["max_tokens"] = 200,
            };

            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(_config.Endpoint, content, ct);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"AI 调用失败 {(int)resp.StatusCode}: {body}");

            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement
                         .GetProperty("choices")[0]
                         .GetProperty("message")
                         .GetProperty("content")
                         .GetString();
            return ParseAction(text);
        }

        private static string BuildPrompt(string history)
        {
            var sb = new StringBuilder();
            sb.AppendLine("这是原神游戏画面的最新截图。");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(history))
            {
                sb.AppendLine("你刚才执行了这些动作（按时间顺序）：");
                sb.AppendLine(history);
                sb.AppendLine();
            }
            sb.AppendLine("请只输出一个 JSON，不要任何解释文字，格式：");
            sb.AppendLine("{\"action\":\"click\"|\"wait\"|\"drag\",\"x\":像素x坐标,\"y\":像素y坐标,\"button\":\"left\"|\"right\",\"duration\":毫秒}");
            sb.AppendLine("- action=click：点击屏幕像素 (x,y)；action=wait：等待 duration 毫秒；action=drag：从 (x,y) 拖拽到 (dx,dy)");
            sb.AppendLine("- 虚拟按键已由本地识别并提供给你，你在 AI 动作里直接用像素坐标");
            sb.AppendLine("- 目标是推进剧情/完成简单任务，不要发无关指令");
            return sb.ToString();
        }

        private static AiAction ParseAction(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new AiAction { Kind = "wait", DurationMs = 1500 };
            try
            {
                // 容错：AI 可能把 JSON 包在 markdown code block 里
                var start = text.IndexOf('{');
                var end = text.LastIndexOf('}');
                if (start < 0 || end <= start) return new AiAction { Kind = "wait", DurationMs = 1500 };
                var json = text.Substring(start, end - start + 1);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                return new AiAction
                {
                    Kind = root.TryGetProperty("action", out var a) ? a.GetString() : "wait",
                    X = root.TryGetProperty("x", out var x) ? x.GetInt32() : 0,
                    Y = root.TryGetProperty("y", out var y) ? y.GetInt32() : 0,
                    DurationMs = root.TryGetProperty("duration", out var d) ? d.GetInt32() : 1000,
                };
            }
            catch
            {
                return new AiAction { Kind = "wait", DurationMs = 1500 };
            }
        }

        /// <summary>
        /// 拆解用户命令（中文自然语言 → JSON 动作序列）。
        /// 返回动作列表 JSON 文本：[{action,x,y,duration},...]
        /// </summary>
        public async Task<string> ParseCommandAsync(string command, string memory, CancellationToken ct = default)
        {
            if (!_config.IsValid)
                throw new InvalidOperationException("AI 供应商配置不完整");

            var prompt =
                "用户下达了游戏指令：" + command +
                (string.IsNullOrWhiteSpace(memory)
                    ? ""
                    : "\n之前拆解经验（可参考微调）：" + memory) +
                "\n请把指令拆解成原子游戏动作序列，输出 JSON 数组（不要解释）：" +
                "[{\"action\":\"click|wait|drag\",\"x\":像素x,\"y\":像素y,\"duration\":毫秒}]。" +
                "像素坐标基于 1920x1080 游戏画面；wait 用于节奏；click 为单次动作。" +
                "之前拆解中出现过的问题请在本次修正（逐步优化）。";

            var payload = new JsonObject
            {
                ["model"] = _config.Model,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "你是原神指令拆解器。把中文游戏指令拆成原子 JSON 动作序列。只输出 JSON。" },
                    new JsonObject { ["role"] = "user", ["content"] = prompt },
                },
                ["temperature"] = 0.2,
                ["max_tokens"] = 300,
            };

            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(_config.Endpoint, content, ct);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"AI 指令拆解失败 {(int)resp.StatusCode}: {body}");
            return body;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }

    /// <summary>AI 输出的动作（本地识别虚拟按键后，AI 只需要给宏观动作）。</summary>
    public sealed class AiAction
    {
        public string Kind { get; set; } = "wait";   // click / wait / drag
        public int X { get; set; }
        public int Y { get; set; }
        public int DurationMs { get; set; } = 1000;
    }
}
