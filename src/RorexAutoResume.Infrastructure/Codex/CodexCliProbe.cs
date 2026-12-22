using System.Diagnostics;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Infrastructure.Codex;

public sealed record CodexCliProbeResult(bool IsSuccess, string Message);

/// <summary>
/// Settings-page check: finds Codex, reads its version and sign-in status, and
/// sends a one-line prompt so an unsupported model is caught before real jobs run.
/// </summary>
public static class CodexCliProbe
{
    private const string ProbePrompt = "Reply with exactly the text OK and nothing else.";

    public static async Task<CodexCliProbeResult> RunAsync(
        CodexCliSettings settings,
        string workRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string executable;
        try
        {
            executable = CodexCliCommand.ResolveExecutable(settings.ExecutablePath);
        }
        catch (Exception exception)
        {
            return new(false, exception.Message);
        }

        var directory = Path.Combine(Path.GetFullPath(workRoot), "probe", Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(directory, "workspace");
        Directory.CreateDirectory(workspace);
        try
        {
            var version = await RunAsync(executable, ["--version"], workspace, null, TimeSpan.FromSeconds(20), cancellationToken)
                .ConfigureAwait(false);
            var login = await RunAsync(executable, ["login", "status"], workspace, null, TimeSpan.FromSeconds(20), cancellationToken)
                .ConfigureAwait(false);
            var versionText = FirstLine(version.Output) ?? "unknown version";
            var loginText = FirstLine(login.Output) ?? FirstLine(login.Error) ?? "unknown sign-in status";
            if (login.ExitCode != 0)
            {
                return new(false, $"{versionText} at {executable}. Not signed in: {loginText}. Run 'codex login' in a terminal.");
            }

            var lastMessage = Path.Combine(directory, "last-message.txt");
            var arguments = CodexCliCommand.BuildArguments(workspace, lastMessage, settings.Model, settings.ReasoningEffort);
            var exec = await RunAsync(executable, arguments, workspace, ProbePrompt, TimeSpan.FromMinutes(3), cancellationToken)
                .ConfigureAwait(false);
            string? failure = null;
            foreach (var line in exec.Output.Split('\n'))
            {
                var codexEvent = CodexCliCommand.ParseEvent(line);
                if (codexEvent.Kind is CodexEventKind.Error or CodexEventKind.TurnFailed &&
                    codexEvent.Message.Length > 0)
                {
                    failure = codexEvent.Message;
                }
            }

            var model = string.IsNullOrWhiteSpace(settings.Model) ? "the model in ~/.codex/config.toml" : settings.Model.Trim();
            if (!string.IsNullOrWhiteSpace(settings.ReasoningEffort))
            {
                model += $" ({settings.ReasoningEffort.Trim()} reasoning)";
            }
            if (exec.ExitCode != 0 || failure is not null)
            {
                var error = CodexCliCommand.ClassifyFailure(failure ?? FirstLine(exec.Error), exec.ExitCode);
                return new(false, $"{versionText}, {loginText}. Test prompt with {model} failed: {error.Message}");
            }

            var reply = File.Exists(lastMessage)
                ? (await File.ReadAllTextAsync(lastMessage, cancellationToken).ConfigureAwait(false)).Trim()
                : string.Empty;
            return new(true, $"{versionText}, {loginText}. Test prompt with {model} answered \"{CodexCliCommand.Sanitize(reply, 60)}\".");
        }
        catch (TimeoutException exception)
        {
            return new(false, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(false, exception.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workspace,
        string? input,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = CodexCliCommand.CreateStartInfo(executable, arguments, workspace)
        };
        process.Start();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), limit.Token).ConfigureAwait(false);
            }

            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Codex CLI did not answer within {timeout.TotalSeconds:0} seconds.");
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
    }

    private static string? FirstLine(string? text) =>
        text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
}
