// A model call as an OpenTelemetry gen_ai CLIENT span named "operation model". Prompts and completions are
// recorded only when the flow's policy turns on llm.capturePrompts (off by default and before any config).
//
//   using var call = FlowhawkSdk.TraceLlm(new LlmRequest("anthropic", "claude-haiku-5-5") { Input = prompt });
//   var reply = await client.Messages.Create(...);
//   call.Record(new LlmResult { Output = text, InputTokens = 12, OutputTokens = 80, FinishReason = "end_turn" });
//   // call.Fail(e) in a catch marks the span as an error
using System.Diagnostics;

namespace Flowhawk.Sdk;

/// <summary>What is being asked: provider (gen_ai.system), model and optional request details.</summary>
public sealed record LlmRequest(string System, string Model)
{
    public string Operation { get; init; } = "chat";
    /// <summary>The prompt; recorded only with capturePrompts.</summary>
    public string? Input { get; init; }
    public long? MaxTokens { get; init; }
    public double? Temperature { get; init; }
}

/// <summary>What the model returned.</summary>
public sealed record LlmResult
{
    /// <summary>The completion; recorded only with capturePrompts.</summary>
    public string? Output { get; init; }
    public string? ResponseModel { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public string? FinishReason { get; init; }
}

public sealed class LlmCall : IDisposable
{
    internal static readonly ActivitySource Source = new("flowhawk-sdk");

    readonly Activity? span;
    readonly string model;
    readonly bool capture;
    string? responseModel;
    bool failed;

    internal LlmCall(LlmRequest r, ActivitySource source)
    {
        var fs = FlowTagger.Current;
        capture = State.PolicyFor(fs?.Flow) is { Llm.CapturePrompts: true };
        model = r.Model;
        var tags = new ActivityTagsCollection
        {
            ["gen_ai.system"] = r.System,
            ["gen_ai.request.model"] = r.Model,
            ["gen_ai.operation.name"] = r.Operation,
        };
        if (r.MaxTokens is { } mt) tags["gen_ai.request.max_tokens"] = mt;
        if (r.Temperature is { } t) tags["gen_ai.request.temperature"] = t;
        if (capture && r.Input is not null) tags["gen_ai.prompt"] = r.Input;
        span = source.StartActivity($"{r.Operation} {r.Model}", ActivityKind.Client, default(ActivityContext), tags);
    }

    /// <summary>The span (null when nothing listens), for extra tags.</summary>
    public Activity? Span => span;

    /// <summary>Records the response on the span (the completion only with capturePrompts).</summary>
    public LlmCall Record(LlmResult r)
    {
        if (r.ResponseModel is not null) responseModel = r.ResponseModel;
        if (r.InputTokens is { } i) span?.SetTag("gen_ai.usage.input_tokens", i);
        if (r.OutputTokens is { } o) span?.SetTag("gen_ai.usage.output_tokens", o);
        if (r.FinishReason is not null) span?.SetTag("gen_ai.response.finish_reasons", new[] { r.FinishReason });
        if (capture && r.Output is not null) span?.SetTag("gen_ai.completion", r.Output);
        return this;
    }

    /// <summary>Marks the call as failed.</summary>
    public void Fail(Exception e)
    {
        failed = true;
        span?.SetTag("error.type", e.GetType().Name);
        span?.AddException(e);
        span?.SetStatus(ActivityStatusCode.Error, e.Message);
    }

    public void Dispose()
    {
        if (span is null) return;
        if (!failed) span.SetTag("gen_ai.response.model", responseModel ?? model);
        span.Dispose();
    }
}
