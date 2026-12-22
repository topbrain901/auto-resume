using System.Text.Json;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Json;
using RorexAutoResume.Infrastructure.Codex;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class CodexCliCommandTests
{
    [Fact]
    public void BuildArguments_RunsExecReadOnlyWithPromptOnStdin()
    {
        var arguments = CodexCliCommand.BuildArguments(@"C:\work", @"C:\work\last.txt", " gpt-6-luna ");

        Assert.Equal("exec", arguments[0]);
        Assert.Contains("--skip-git-repo-check", arguments);
        Assert.Contains("--ephemeral", arguments);
        Assert.Contains("--json", arguments);
        Assert.Equal("read-only", arguments[arguments.ToList().IndexOf("--sandbox") + 1]);
        Assert.Equal(@"C:\work", arguments[arguments.ToList().IndexOf("--cd") + 1]);
        Assert.Equal(@"C:\work\last.txt", arguments[arguments.ToList().IndexOf("--output-last-message") + 1]);
        Assert.Equal("gpt-6-luna", arguments[arguments.ToList().IndexOf("--model") + 1]);
        Assert.Equal("-", arguments[^1]);
    }

    [Fact]
    public void BuildArguments_OmitsModelAndReasoningEffortWhenBlank()
    {
        var arguments = CodexCliCommand.BuildArguments(@"C:\work", @"C:\work\last.txt", "  ", " ");

        Assert.DoesNotContain("--model", arguments);
        Assert.DoesNotContain("--config", arguments);
    }

    [Fact]
    public void BuildArguments_OverridesReasoningEffortBeforeThePrompt()
    {
        var arguments = CodexCliCommand.BuildArguments(@"C:\work", @"C:\work\last.txt", null, " High ");

        var index = arguments.ToList().IndexOf("--config");
        Assert.True(index > 0);
        Assert.Equal("model_reasoning_effort=high", arguments[index + 1]);
        Assert.Equal("-", arguments[^1]);
    }

    [Theory]
    [InlineData("very high")]
    [InlineData("high\"")]
    [InlineData("x;y")]
    public void BuildArguments_RejectsInvalidReasoningEffort(string effort)
    {
        Assert.Throws<TailorWorkerConfigurationException>(
            () => CodexCliCommand.BuildArguments(@"C:\work", @"C:\work\last.txt", null, effort));
    }

    [Theory]
    [InlineData("gpt 6")]
    [InlineData("gpt-6\" --dangerously-bypass-approvals-and-sandbox")]
    [InlineData("-c")]
    public void ValidateModel_RejectsUnsafeNames(string model)
    {
        Assert.Throws<TailorWorkerConfigurationException>(() => CodexCliCommand.ValidateModel(model));
    }

    [Fact]
    public void ParseEvent_ReadsCodexJsonLines()
    {
        var message = CodexCliCommand.ParseEvent(
            """{"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"{\"ok\":true}"}}""");
        var warning = CodexCliCommand.ParseEvent(
            """{"type":"item.completed","item":{"id":"item_0","type":"error","message":"Model metadata not found."}}""");
        var error = CodexCliCommand.ParseEvent("""{"type":"error","message":"boom"}""");
        var failed = CodexCliCommand.ParseEvent("""{"type":"turn.failed","error":{"message":"bad model"}}""");
        var completed = CodexCliCommand.ParseEvent("""{"type":"turn.completed","usage":{"input_tokens":1}}""");
        var reasoning = CodexCliCommand.ParseEvent("""{"type":"item.started","item":{"type":"reasoning"}}""");
        var plain = CodexCliCommand.ParseEvent("not json");

        Assert.Equal(CodexEventKind.AgentMessage, message.Kind);
        Assert.Equal("""{"ok":true}""", message.Message);
        Assert.Equal(CodexEventKind.Warning, warning.Kind);
        Assert.Equal(CodexEventKind.Error, error.Kind);
        Assert.Equal("boom", error.Message);
        Assert.Equal(CodexEventKind.TurnFailed, failed.Kind);
        Assert.Equal("bad model", failed.Message);
        Assert.Equal(CodexEventKind.TurnCompleted, completed.Kind);
        Assert.Equal(CodexEventKind.Activity, reasoning.Kind);
        Assert.Equal("reasoning", reasoning.ItemType);
        Assert.Equal(CodexEventKind.Other, plain.Kind);
        Assert.Equal(CodexEventKind.None, CodexCliCommand.ParseEvent("  ").Kind);
    }

    [Fact]
    public void ClassifyFailure_MapsCodexMessagesToDispatcherExceptions()
    {
        Assert.IsType<TailorWorkerConfigurationException>(CodexCliCommand.ClassifyFailure(
            "The 'gpt-6.2-sol' model is not supported when using Codex with a ChatGPT account.",
            1));
        Assert.IsType<TailorWorkerLoginRequiredException>(CodexCliCommand.ClassifyFailure(
            "Not logged in. Run codex login.",
            1));
        var throttle = Assert.IsType<TailorWorkerThrottleException>(CodexCliCommand.ClassifyFailure(
            "You've hit your usage limit. Try again in 2 hours.",
            1));
        Assert.True(throttle.SuggestedCooldown > TimeSpan.Zero);

        var generic = CodexCliCommand.ClassifyFailure("stream disconnected", 2);
        Assert.IsType<InvalidOperationException>(generic);
        Assert.Contains("code 2", generic.Message);
    }

    [Fact]
    public void ResolveExecutable_AcceptsAnExistingPathAndRejectsAMissingOne()
    {
        var directory = Directory.CreateTempSubdirectory("rorex-codex-path-");
        try
        {
            var executable = Path.Combine(directory.FullName, "codex.cmd");
            File.WriteAllText(executable, "@echo off");

            Assert.Equal(executable, CodexCliCommand.ResolveExecutable(executable));
            Assert.Equal(executable, CodexCliCommand.ResolveExecutable(Path.Combine(directory.FullName, "codex")));
            Assert.Throws<TailorWorkerConfigurationException>(
                () => CodexCliCommand.ResolveExecutable(Path.Combine(directory.FullName, "missing.exe")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

public sealed class CodexPromptAndRoutingTests
{
    private const string JobDescription = "Senior Backend Engineer at Acme. Build Python services on AWS.";

    [Fact]
    public void BuildWithInstructions_AppendsTheJobDescriptionAfterThePrompt()
    {
        var prompt = ResumeTailoringPrompt.BuildWithInstructions("  Reply with resume JSON.  ", $"  {JobDescription}  ");

        Assert.StartsWith("Reply with resume JSON.", prompt);
        Assert.Contains("JOB DESCRIPTION", prompt);
        Assert.EndsWith(JobDescription, prompt);
    }

    [Fact]
    public void BuildWithInstructions_ReplacesThePlaceholder()
    {
        var prompt = ResumeTailoringPrompt.BuildWithInstructions(
            $"Before\n<jd>{ResumeTailoringPrompt.JobDescriptionPlaceholder}</jd>\nAfter",
            JobDescription);

        Assert.Equal($"Before\n<jd>{JobDescription}</jd>\nAfter", prompt);
    }

    [Fact]
    public void BuildWithInstructions_RequiresAPrompt()
    {
        var error = Assert.Throws<ArgumentException>(
            () => ResumeTailoringPrompt.BuildWithInstructions(" ", JobDescription));

        Assert.Contains("Codex CLI prompt is required", error.Message);
    }

    [Fact]
    public void Routing_ResolvesSourceAndPromptPerCandidate()
    {
        CandidateProjectSettings[] projects =
        [
            new() { LegalName = "Brandon Rossler", ChatGptProjectUrl = "https://chatgpt.com/g/brandon/project" },
            new() { LegalName = "Andrew Smith", ResumeSource = ResumeJsonSource.CodexCli, CodexPrompt = "Andrew prompt" },
            new() { LegalName = "No Prompt", ResumeSource = ResumeJsonSource.CodexCli }
        ];

        Assert.Equal(ResumeJsonSource.ChatGpt, CandidateProjectRouting.ResolveSource(projects, "brandon rossler"));
        Assert.Equal(ResumeJsonSource.CodexCli, CandidateProjectRouting.ResolveSource(projects, " ANDREW  SMITH "));
        Assert.Equal("Andrew prompt", CandidateProjectRouting.ResolveCodexPrompt(projects, "Andrew Smith"));
        Assert.Contains("Codex CLI prompt", Assert.Throws<InvalidOperationException>(
            () => CandidateProjectRouting.ResolveCodexPrompt(projects, "No Prompt")).Message);
        Assert.Contains("ChatGPT project URL", Assert.Throws<InvalidOperationException>(
            () => CandidateProjectRouting.Resolve(projects, "Andrew Smith")).Message);
        Assert.Throws<InvalidOperationException>(() => CandidateProjectRouting.ResolveSource(projects, "Unknown"));
    }

    [Fact]
    public async Task SettingsStore_SavesCodexCandidatesWithoutAProjectUrlAndRequiresTheirPrompt()
    {
        var directory = Directory.CreateTempSubdirectory("rorex-codex-settings-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var store = new JsonInfrastructureAppSettingsStore(path);
            var settings = new InfrastructureAppSettings
            {
                Runtime = new RorexAutoResume.Core.Configuration.AutoResumeSettings
                {
                    DataDirectory = directory.FullName,
                    ArtifactDirectory = directory.FullName,
                    WorkerExecutablePath = "app.exe"
                },
                ChatGptProjectUrl = "https://chatgpt.com/g/default/project",
                SharedWebViewUserDataDirectory = Path.Combine(directory.FullName, "WebView2"),
                CandidateProjects =
                [
                    new()
                    {
                        LegalName = "Andrew Smith",
                        ResumeSource = ResumeJsonSource.CodexCli,
                        CodexPrompt = "Reply with one fenced JSON object."
                    }
                ],
                Codex = new CodexCliSettings { ExecutablePath = "codex", Model = "gpt-6-luna" }
            };

            await store.SaveAsync(settings);
            var loaded = await store.LoadAsync();

            Assert.NotNull(loaded);
            var candidate = Assert.Single(loaded.CandidateProjects);
            Assert.Equal(ResumeJsonSource.CodexCli, candidate.ResumeSource);
            Assert.Equal("Reply with one fenced JSON object.", candidate.CodexPrompt);
            Assert.Equal("gpt-6-luna", loaded.Codex.Model);
            Assert.Contains("\"codexCli\"", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);

            var withoutPrompt = settings with
            {
                CandidateProjects = [settings.CandidateProjects[0] with { CodexPrompt = " " }]
            };
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(withoutPrompt));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SettingsWrittenBeforeCodexSupportLoadAsChatGptCandidates()
    {
        const string json =
            """
            {"runtime":{},"candidateProjects":[{"legalName":"Brandon","chatGptProjectUrl":"https://chatgpt.com/g/b/project"}]}
            """;

        var settings = JsonSerializer.Deserialize<InfrastructureAppSettings>(
            json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(settings);
        Assert.Equal(ResumeJsonSource.ChatGpt, settings.CandidateProjects[0].ResumeSource);
        Assert.Equal("codex", settings.Codex.ExecutablePath);
    }
}

/// <summary>
/// Runs the worker against a fake codex.cmd so the process plumbing (batch shim,
/// stdin prompt, JSONL events, last-message file, exit codes) is exercised.
/// </summary>
public sealed class CodexCliTailorWorkerTests : IDisposable
{
    private const string FakeScript =
        """
        # The worker quotes every argument for cmd.exe; recover them from the shim.
        $args = @([regex]::Matches($env:FAKE_CODEX_ARGS, '"([^"]*)"') | ForEach-Object { $_.Groups[1].Value })
        $out = $null
        $model = ''
        for ($i = 0; $i -lt $args.Count; $i++) {
            if ($args[$i] -eq '--output-last-message') { $out = $args[$i + 1] }
            if ($args[$i] -eq '--model') { $model = $args[$i + 1] }
        }
        $prompt = [Console]::In.ReadToEnd()
        [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'captured-prompt.txt'), $prompt)
        [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'captured-args.txt'), ($args -join "`n"))
        Write-Output '{"type":"thread.started","thread_id":"t1"}'
        Write-Output '{"type":"turn.started"}'
        if ($model -eq 'unsupported-model') {
            Write-Output '{"type":"error","message":"The ''unsupported-model'' model is not supported when using Codex with a ChatGPT account."}'
            Write-Output '{"type":"turn.failed","error":{"message":"The ''unsupported-model'' model is not supported when using Codex with a ChatGPT account."}}'
            exit 1
        }
        if ($model -eq 'prose-model') {
            [IO.File]::WriteAllText($out, 'Here is a summary of the job instead of JSON.')
        } else {
            [IO.File]::WriteAllText($out, "Here you go:`n``````json`n{""name"":""Andrew Smith"",""summary"":[""Built Python services.""]}`n``````")
        }
        Write-Output '{"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"done"}}'
        Write-Output '{"type":"turn.completed","usage":{"input_tokens":1,"output_tokens":1}}'
        exit 0
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rorex-codex-worker-");
    private readonly string _executable;

    public CodexCliTailorWorkerTests()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "fake-codex.ps1"), FakeScript);
        _executable = Path.Combine(_directory.FullName, "codex.cmd");
        File.WriteAllText(
            _executable,
            "@echo off\r\nset FAKE_CODEX_ARGS=%*\r\npowershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"%~dp0fake-codex.ps1\"\r\nexit /b %ERRORLEVEL%\r\n");
    }

    public void Dispose()
    {
        try
        {
            _directory.Delete(recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task ExecuteAsync_SendsPromptAndJobDescriptionAndParsesTheFinalMessage()
    {
        var worker = CreateWorker("gpt-6-luna", "Use the Andrew Smith resume rules.");
        var progress = new List<WorkerProgress>();

        var result = await worker.ExecuteAsync(CreateRequest(), new SyncProgress(progress.Add));

        Assert.Equal("Andrew Smith", result.Resume.Name);
        Assert.Equal(CodexCliTailorWorker.AdapterName, result.Metadata!["adapter"]);
        Assert.Equal("gpt-6-luna", result.Metadata["model"]);
        var prompt = File.ReadAllText(Path.Combine(_directory.FullName, "captured-prompt.txt"));
        Assert.StartsWith("Use the Andrew Smith resume rules.", prompt);
        Assert.Contains("Senior Backend Engineer at Acme", prompt);
        var arguments = File.ReadAllLines(Path.Combine(_directory.FullName, "captured-args.txt"));
        Assert.Contains("read-only", arguments);
        Assert.Contains("model_reasoning_effort=low", arguments);
        Assert.Equal("low", result.Metadata["reasoning_effort"]);
        Assert.Equal("-", arguments[^1]);
        Assert.Contains(progress, value => value.Stage == "resume_validated");
        Assert.False(Directory.Exists(Path.Combine(_directory.FullName, "work", "runs")) &&
                     Directory.EnumerateFileSystemEntries(Path.Combine(_directory.FullName, "work", "runs")).Any());
    }

    [Fact]
    public async Task ExecuteAsync_StopsWithAConfigurationErrorWhenCodexRejectsTheModel()
    {
        var worker = CreateWorker("unsupported-model", "Prompt");

        var error = await Assert.ThrowsAsync<TailorWorkerConfigurationException>(
            () => worker.ExecuteAsync(CreateRequest()));

        Assert.Contains("not supported", error.Message);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_directory.FullName, "diagnostics"), "*codex-worker*.txt"));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsAnswersWithoutResumeJson()
    {
        var worker = CreateWorker("prose-model", "Prompt");

        await Assert.ThrowsAsync<TailorWorkerInvalidResponseException>(
            () => worker.ExecuteAsync(CreateRequest()));
    }

    [Fact]
    public async Task ExecuteAsync_RequiresACandidatePrompt()
    {
        var worker = CreateWorker("gpt-6-luna", "   ");

        await Assert.ThrowsAsync<TailorWorkerConfigurationException>(
            () => worker.ExecuteAsync(CreateRequest()));
        Assert.False(File.Exists(Path.Combine(_directory.FullName, "captured-prompt.txt")));
    }

    private CodexCliTailorWorker CreateWorker(string model, string prompt) =>
        new(
            1,
            () => new CodexCliSettings { ExecutablePath = _executable, Model = model, ReasoningEffort = "low" },
            _ => prompt,
            Path.Combine(_directory.FullName, "work"),
            Path.Combine(_directory.FullName, "diagnostics"),
            TimeSpan.FromMinutes(2));

    private static TailorWorkerRequest CreateRequest() =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new TailorJobInput(
                new Uri("https://jobs.example.com/1"),
                "Acme",
                "Senior Backend Engineer",
                "Senior Backend Engineer at Acme. Build Python services on AWS. " + new string('x', 200),
                "client-1",
                "Andrew Smith"),
            1,
            0);

    private sealed class SyncProgress(Action<WorkerProgress> report) : IProgress<WorkerProgress>
    {
        public void Report(WorkerProgress value) => report(value);
    }
}
