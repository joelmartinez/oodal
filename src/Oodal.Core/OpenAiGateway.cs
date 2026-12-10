using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Oodal.Core;

// Thrown when the provider rejects the credential itself (HTTP 401 or
// 403 on a call that carried it). Callers stop on this: a rejected key
// is a gate for the operator, never something to retry blindly or
// route around (Phase 3 key-verification rule).
public sealed class OpenAiAuthException : InvalidOperationException
{
    public OpenAiAuthException(string message) : base(message) { }
}

// A gateway that can report the billable calls it made. The loop
// drains this after Judge and logs the entries on the run record.
public interface IModelUsageLog
{
    IReadOnlyList<ModelCallUsage> DrainUsage();
}

// Credentials are supplied at runtime and never persisted by the gateway.
public interface IOpenAiCredentialProvider
{
    string GetApiKey();
}

public sealed class StaticOpenAiCredential : IOpenAiCredentialProvider
{
    private readonly string _key;
    public StaticOpenAiCredential(string key) => _key = key;
    public string GetApiKey() => _key;
}

public sealed class EnvironmentOpenAiCredential : IOpenAiCredentialProvider
{
    private readonly string _variable;
    public EnvironmentOpenAiCredential(string variable = "OPENAI_API_KEY") => _variable = variable;

    public string GetApiKey() =>
        Environment.GetEnvironmentVariable(_variable) is { Length: > 0 } key
            ? key
            : throw new InvalidOperationException($"Environment variable {_variable} is not set; the openai gateway's 'env' credential source needs it at runtime (it is never stored in configuration).");
}

public sealed class OpenAiModelPrice
{
    public double InputPerMillion { get; set; }
    public double OutputPerMillion { get; set; }
}

// Operator configuration for the live gateway. Model names and prices
// live here, never in code (ARCHITECTURE.md §5); the credential itself
// never appears in configuration at all — only its source does.
public sealed class OpenAiGatewayConfig
{
    public string JudgeModel { get; set; } = "";
    public string ExpandModel { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public Dictionary<string, OpenAiModelPrice> Prices { get; set; } = new();
}

// Live OpenAI gateway (roadmap M1): Judge returns a structured
// distribution over exactly the supplied candidates plus UNKNOWN via
// the chat-completions structured-output mode; Expand proposes new
// candidates in the same shape. Every call's provider-reported token
// usage is logged, with cost estimated from configured prices.
public sealed class OpenAiGateway : IModelGateway, IModelUsageLog
{
    private readonly OpenAiGatewayConfig _config;
    private readonly IOpenAiCredentialProvider _credential;
    private readonly HttpClient _http;
    private readonly List<ModelCallUsage> _usage = new();

    public OpenAiGateway(OpenAiGatewayConfig config, IOpenAiCredentialProvider credential, HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(config.JudgeModel)) throw new InvalidOperationException("OpenAI gateway needs a judge model name in configuration (model-gateway.json \"judgeModel\").");
        if (string.IsNullOrWhiteSpace(config.ExpandModel)) throw new InvalidOperationException("OpenAI gateway needs an expand model name in configuration (model-gateway.json \"expandModel\").");
        _config = config;
        _credential = credential;
        _http = http ?? new HttpClient();
    }

    public IReadOnlyList<ModelCallUsage> DrainUsage()
    {
        var drained = _usage.ToList();
        _usage.Clear();
        return drained;
    }

    public DecisionDistribution Judge(string runId, Observation observation, IReadOnlyList<Candidate> candidates, DateTimeOffset now)
    {
        var ids = candidates.Select(c => c.Id).Append(Candidate.UnknownId).ToList();
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("entries"),
            ["properties"] = new JsonObject
            {
                ["entries"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = ids.Count,
                    ["maxItems"] = ids.Count,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("candidateId", "probability", "rationale"),
                        ["properties"] = new JsonObject
                        {
                            ["candidateId"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ids.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()) },
                            ["probability"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                            ["rationale"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
        };

        var system =
            "You are the Judge in an operations-triage loop. You receive one observation and a fixed set of candidate explanations. " +
            "Return a probability distribution over exactly those candidates plus UNKNOWN: one entry per candidate id and one for UNKNOWN, no others. " +
            "Probabilities are your honest degrees of belief that each candidate is the correct explanation or handling for this observation, and they must sum to 1. " +
            "Give UNKNOWN real mass whenever the observation lacks the evidence to discriminate, or the true cause may sit outside the supplied set; do not force confidence. " +
            "Each rationale is one short sentence grounded in the observation's evidence.";
        var user = new JsonObject
        {
            ["observation"] = ObservationJson(observation),
            ["candidates"] = new JsonArray(candidates.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id,
                ["title"] = c.Title,
                ["description"] = c.Description,
                ["evidenceFor"] = new JsonArray(c.EvidenceFor.Select(e => (JsonNode)JsonValue.Create(e)).ToArray()),
                ["evidenceAgainst"] = new JsonArray(c.EvidenceAgainst.Select(e => (JsonNode)JsonValue.Create(e)).ToArray()),
            }).ToArray()),
        };

        var content = Chat(_config.JudgeModel, "judge", system, user.ToJsonString(), "decision_distribution", schema);
        using var doc = JsonDocument.Parse(content);
        var entries = new List<DistributionEntry>();
        foreach (var e in doc.RootElement.GetProperty("entries").EnumerateArray())
        {
            entries.Add(new DistributionEntry
            {
                CandidateId = e.GetProperty("candidateId").GetString() ?? "",
                Probability = Math.Clamp(e.GetProperty("probability").GetDouble(), 0.0, 1.0),
                Rationale = e.GetProperty("rationale").GetString() ?? "",
            });
        }

        // The schema constrains the shape, but the invariants are the
        // loop's contract: exactly the supplied ids, each once. A
        // malformed set is a failed call, never something to patch up
        // by inventing or dropping candidates.
        var actual = entries.Select(e => e.CandidateId).ToList();
        if (actual.Count != ids.Count || ids.Any(id => actual.Count(a => a == id) != 1))
            throw new InvalidOperationException($"OpenAI Judge returned entries [{string.Join(", ", actual)}], which do not match the supplied candidate set plus UNKNOWN [{string.Join(", ", ids)}].");
        var sum = entries.Sum(e => e.Probability);
        if (sum <= 0) throw new InvalidOperationException("OpenAI Judge returned a distribution whose probabilities sum to zero.");
        if (Math.Abs(sum - 1.0) > 1e-9)
            foreach (var e in entries) e.Probability /= sum; // proportional normalization; relative beliefs are the model's, the sum is arithmetic

        var distribution = new DecisionDistribution
        {
            Id = $"dist-{runId}",
            RunId = runId,
            ObservationId = observation.Id,
            Entries = entries,
            Model = new ModelInfo { Gateway = "openai", ModelName = _config.JudgeModel },
            GeneratedAt = FakeModelGateway.FormatTime(now),
            CandidateSetHash = null,
        };
        distribution.ValidateAgainst(candidates.Select(c => c.Id).ToList());
        return distribution;
    }

    public IReadOnlyList<Candidate> Expand(Observation observation, IReadOnlyList<Candidate> candidates)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("candidates"),
            ["properties"] = new JsonObject
            {
                ["candidates"] = new JsonObject
                {
                    ["type"] = "array",
                    ["maxItems"] = 3,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("title", "description", "rationale"),
                        ["properties"] = new JsonObject
                        {
                            ["title"] = new JsonObject { ["type"] = "string" },
                            ["description"] = new JsonObject { ["type"] = "string" },
                            ["rationale"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
        };

        var system =
            "You are the Expand step in an operations-triage loop. Recall produced the supplied candidates for one observation, and the set may be missing the true cause. " +
            "Propose up to three additional candidate explanations, each genuinely distinct from the supplied candidates and from each other. " +
            "Propose none if the supplied set already covers the plausible space. Proposals are hypotheses for a later Judge call, not decisions.";
        var user = new JsonObject
        {
            ["observation"] = ObservationJson(observation),
            ["existingCandidates"] = new JsonArray(candidates.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id,
                ["title"] = c.Title,
                ["description"] = c.Description,
            }).ToArray()),
        };

        var content = Chat(_config.ExpandModel, "expand", system, user.ToJsonString(), "candidate_proposals", schema);
        using var doc = JsonDocument.Parse(content);
        var taken = candidates.Select(c => c.Id).ToHashSet();
        var proposed = new List<Candidate>();
        var n = 0;
        foreach (var c in doc.RootElement.GetProperty("candidates").EnumerateArray())
        {
            n++;
            var title = c.GetProperty("title").GetString() ?? $"Expanded candidate {n}";
            var id = $"cand-expand-{n}-{Slug(title)}";
            var baseId = id;
            var suffix = 2;
            while (!taken.Add(id)) id = $"{baseId}-{suffix++}";
            proposed.Add(new Candidate
            {
                Id = id,
                Title = title,
                Description = c.GetProperty("description").GetString() ?? "",
                Origin = "expand",
                EvidenceFor = new List<string> { c.GetProperty("rationale").GetString() ?? "" },
            });
        }
        return proposed;
    }

    private static JsonObject ObservationJson(Observation observation) => new()
    {
        ["id"] = observation.Id,
        ["kind"] = observation.Kind,
        ["sender"] = observation.Sender,
        ["subject"] = observation.Subject,
        ["summary"] = observation.Summary,
        ["tags"] = new JsonArray(observation.Tags.Select(t => (JsonNode)JsonValue.Create(t)).ToArray()),
    };

    private string Chat(string model, string callKind, string system, string user, string schemaName, JsonObject schema)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = schemaName,
                    ["strict"] = true,
                    ["schema"] = schema,
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.BaseUrl.TrimEnd('/')}/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credential.GetApiKey());
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = _http.Send(request);
        var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new OpenAiAuthException($"OpenAI rejected the credential (HTTP {(int)response.StatusCode}) on the {callKind} call with model '{model}'. Stopping: the key is a gate for the operator, not something to retry or route around. Response: {Truncate(text)}");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"OpenAI {callKind} call with model '{model}' failed with HTTP {(int)response.StatusCode}: {Truncate(text)}");

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.TryGetProperty("usage", out var usage))
        {
            var prompt = usage.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : 0;
            var completion = usage.TryGetProperty("completion_tokens", out var c) ? c.GetInt32() : 0;
            var total = usage.TryGetProperty("total_tokens", out var t) ? t.GetInt32() : prompt + completion;
            double? cost = null;
            if (_config.Prices.TryGetValue(model, out var price))
                cost = prompt / 1_000_000.0 * price.InputPerMillion + completion / 1_000_000.0 * price.OutputPerMillion;
            _usage.Add(new ModelCallUsage
            {
                Gateway = "openai",
                ModelName = model,
                CallKind = callKind,
                PromptTokens = prompt,
                CompletionTokens = completion,
                TotalTokens = total,
                EstimatedCostUsd = cost,
            });
        }

        var content = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException($"OpenAI {callKind} call with model '{model}' returned no message content.");
        return content;
    }

    private static string Truncate(string text) => text.Length <= 400 ? text : text[..400] + "…";

    private static string Slug(string title)
    {
        var slug = new string(title.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        slug = slug.Trim('-');
        return slug.Length <= 40 ? slug : slug[..40].TrimEnd('-');
    }
}
