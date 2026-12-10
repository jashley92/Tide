using AwesomeAssertions;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Assist;
using Tide.Application.Intake;
using Tide.Infrastructure.Assist;
using Xunit.Abstractions;

namespace Tide.UnitTests;

/// <summary>
/// The offline evaluation's script (epic 18.3): scores the provider set up in this shell's <c>Ai__*</c> variables on the
/// evaluation set, and writes the results as Markdown. Skipped unless <c>TIDE_AI_EVAL=1</c>; refused in CI and wherever
/// the environment isn't Development (<see cref="AiEvaluation.Refusal"/>), so it never runs on a server or calls a model
/// from a build. See docs/development/testing.md, "The AI evaluation set".
/// </summary>
public class AiEvaluationRun(ITestOutputHelper output)
{
    public const string Variable = "TIDE_AI_EVAL";

    /// <summary>The evaluation set, from the source folder: it's data for developers, not shipped with TIDE.</summary>
    public static EvaluationSet ReadTheSet() =>
        EvaluationSet.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "AiEvaluation", "evaluation-set.json")));

    [AiEvaluationFact]
    public async Task TheConfiguredProvider_OnTheEvaluationSet()
    {
        if (AiEvaluation.Refusal(Environment.GetEnvironmentVariable) is { } refused) Assert.Fail(refused);
        var ai = new AiOptions
        {
            Provider = Setting("Provider") ?? "",
            Endpoint = Setting("Endpoint") ?? "",
            Deployment = Setting("Deployment") ?? "",
            ApiKey = Setting("ApiKey") ?? "",
            TimeoutSeconds = int.TryParse(Setting("TimeoutSeconds"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 120,
        };
        using var provider = new AzureOpenAiAssistant(new StaticOptionsMonitor<AiOptions>(ai), new StaticOptionsMonitor<IntakeOptions>(new IntakeOptions()),
            NullLogger<AzureOpenAiAssistant>.Instance);

        provider.Configured.Should().BeTrue("the AI provider must be set up in the Ai__* variables (Ai__Provider and its settings)");

        var result = await AiEvaluation.RunAsync(new(provider.Provider, provider.Model, provider.AnswerAsync), ReadTheSet());

        var markdown = result.ToMarkdown();
        var file = Path.Combine(Environment.GetEnvironmentVariable("TIDE_AI_EVAL_OUT") is { Length: > 0 } dir ? dir : Path.GetTempPath(),
            $"tide-ai-evaluation-{result.RanAtUtc:yyyyMMdd-HHmm}.md");
        await File.WriteAllTextAsync(file, markdown);
        output.WriteLine(markdown);
        output.WriteLine("Written to " + file);
    }

    private static string? Setting(string name) => Environment.GetEnvironmentVariable("Ai__" + name);
}

/// <summary>A fact that runs only when <c>TIDE_AI_EVAL=1</c>: the evaluation calls a real model, so it's never part of a
/// normal test run.</summary>
public sealed class AiEvaluationFactAttribute : FactAttribute
{
    public AiEvaluationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(AiEvaluationRun.Variable) != "1")
            Skip = $"Set {AiEvaluationRun.Variable}=1 to score the configured AI provider on the evaluation set (docs/development/testing.md).";
    }
}
