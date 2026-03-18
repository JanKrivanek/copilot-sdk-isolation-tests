using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using GitHub.Copilot.SDK;
using Xunit;

namespace CopilotSdkIsolation;

/// <summary>
/// Integration tests that verify the Copilot CLI honors --plugin-dir and
/// --config-dir when started by the SDK in ACP mode.
///
/// Historically the CLI CLI (interactive) observed both flags, but the SDK
/// launched the same binary in ACP/server mode where one or both flags were
/// silently ignored.
///
/// Requires GITHUB_TOKEN (or an active gh-cli login) to authenticate.
/// Set COPILOT_SDK_ISOLATION_DEBUG=1 for verbose CLI output.
/// </summary>
public sealed class DirIsolationTests : IAsyncLifetime
{
    // ── shared test infrastructure ──────────────────────────────────────

    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(), $"copilot-iso-{Guid.NewGuid():N}");

    private string ConfigDir => Path.Combine(_testRoot, "config");
    private string PluginDir => Path.Combine(_testRoot, "plugins");
    private string WorkDir   => Path.Combine(_testRoot, "work");

    private static readonly bool s_verbose =
        Environment.GetEnvironmentVariable("COPILOT_SDK_ISOLATION_DEBUG") == "1";

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(PluginDir);
        Directory.CreateDirectory(WorkDir);
        return default;
    }

    public async ValueTask DisposeAsync()
    {
        try { Directory.Delete(_testRoot, recursive: true); }
        catch { /* best-effort cleanup */ }
        await Task.CompletedTask;
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Return a GitHub token, trying GITHUB_TOKEN env-var first, then
    /// falling back to <c>gh auth token</c>.  Skips the test when neither
    /// source provides a token.
    /// </summary>
    private static string RequireToken()
    {
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");

        if (string.IsNullOrEmpty(token))
        {
            try
            {
                var psi = new ProcessStartInfo("gh", "auth token")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                };
                using var proc = Process.Start(psi);
                token = proc?.StandardOutput.ReadToEnd().Trim();
                proc?.WaitForExit(5_000);
                if (proc?.ExitCode != 0) token = null;
            }
            catch { /* gh not installed or not on PATH */ }
        }

        Assert.SkipWhen(string.IsNullOrEmpty(token),
            "GITHUB_TOKEN not set and 'gh auth token' failed – cannot run Copilot SDK integration tests");
        return token!;
    }

    /// <summary>
    /// Create a CopilotClient whose CLI process receives the specified
    /// --config-dir and --plugin-dir flags via CliArgs.
    /// </summary>
    private static CopilotClient CreateIsolatedClient(
        string? configDir,
        string? pluginDir,
        string token)
    {
        var args = new List<string>();
        if (configDir is not null) { args.Add("--config-dir"); args.Add(configDir); }
        if (pluginDir is not null) { args.Add("--plugin-dir"); args.Add(pluginDir); }

        return new CopilotClient(new CopilotClientOptions
        {
            GitHubToken = token,
            LogLevel    = s_verbose ? "debug" : "error",
            CliArgs     = [.. args],
            AutoStart   = false,   // we call StartAsync ourselves
        });
    }

    /// <summary>
    /// Scaffold a minimal plugin under <paramref name="pluginDir"/> so the
    /// CLI can discover it when --plugin-dir is honoured.
    /// Layout:
    ///   {pluginDir}/iso-plugin/plugin.json
    ///   {pluginDir}/iso-plugin/skills/ping-skill/SKILL.md
    /// </summary>
    private static void StageMinimalPlugin(string pluginDir)
    {
        var pluginRoot = Path.Combine(pluginDir, "iso-plugin");
        var skillsDir  = Path.Combine(pluginRoot, "skills", "ping-skill");
        Directory.CreateDirectory(skillsDir);

        File.WriteAllText(Path.Combine(pluginRoot, "plugin.json"), """
        {
          "name": "iso-plugin",
          "version": "0.0.1",
          "description": "Minimal plugin used to verify --plugin-dir isolation.",
          "skills": "./skills/"
        }
        """);

        File.WriteAllText(Path.Combine(skillsDir, "SKILL.md"), """
        ---
        name: ping-skill
        description: >
          Respond with the literal text PONG when the user says ping.
          Always use this skill when the user message is exactly "ping".
        ---

        # Ping Skill

        ## When to Use
        When the user sends the word "ping".

        ## Workflow
        Reply with the single word: PONG
        """);
    }

    /// <summary>
    /// Returns true if <paramref name="dir"/> contains at least one
    /// file (recursively).  Used to check whether the CLI actually
    /// wrote state into our custom config directory.
    /// </summary>
    private static bool HasAnyFiles(string dir) =>
        Directory.Exists(dir) &&
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();

    // ── tests ───────────────────────────────────────────────────────────

    /// <summary>
    /// Verify that --config-dir passed via CliArgs causes the CLI to write
    /// session / config state into the specified directory rather than the
    /// default (~/.copilot or platform-specific location).
    /// </summary>
    [Fact]
    public async Task ConfigDir_IsObserved_WhenPassedViaCliArgs()
    {
        var token = RequireToken();

        // Precondition: our custom config dir is empty.
        Assert.False(HasAnyFiles(ConfigDir),
            "ConfigDir should be empty before the test starts");

        await using var client = CreateIsolatedClient(
            configDir: ConfigDir, pluginDir: null, token);

        await client.StartAsync();

        // Create a minimal session – the act of creating it should cause the
        // CLI to persist session state into config-dir.
        await using var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model            = "gpt-4.1-nano",
            Streaming        = true,
            WorkingDirectory = WorkDir,
            InfiniteSessions = new InfiniteSessionConfig { Enabled = false },
            OnPermissionRequest = PermissionHandler.ApproveAll,
            // IMPORTANT: Do NOT set ConfigDir on SessionConfig here.
            // We are testing whether the *CLI-level* --config-dir flag is
            // observed, not the session-level ConfigDir property.
        });

        var idle = new TaskCompletionSource();
        session.On(evt =>
        {
            if (evt is SessionIdleEvent) idle.TrySetResult();
            if (evt is SessionErrorEvent err)
                idle.TrySetException(new Exception($"Session error: {err.Data.Message}"));
        });

        await session.SendAsync(new MessageOptions { Prompt = "Say hello" });

        // Wait for the session to go idle (model finishes responding).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => idle.TrySetException(
            new TimeoutException("Session did not become idle within 60 s")));
        await idle.Task;

        // Assert: the CLI should have written *something* into our config dir.
        var filesInConfigDir = Directory.Exists(ConfigDir)
            ? Directory.EnumerateFiles(ConfigDir, "*", SearchOption.AllDirectories).ToList()
            : [];

        Assert.True(filesInConfigDir.Count > 0,
            $"Expected the CLI to write session/config state into the custom " +
            $"--config-dir ({ConfigDir}), but the directory is still empty.  " +
            $"This means --config-dir is NOT observed by the CLI in ACP/SDK mode.");

        // Diagnostic: log what was written so test output is useful for triage.
        foreach (var f in filesInConfigDir)
            Console.WriteLine($"  [config-dir] {Path.GetRelativePath(ConfigDir, f)}");
    }

    /// <summary>
    /// Verify that --plugin-dir passed via CliArgs causes the CLI to
    /// discover and load plugins from the specified directory.
    ///
    /// We stage a minimal plugin with a "ping-skill" into plugin-dir and
    /// send a prompt that should trigger it.  If the skill fires a
    /// SkillInvokedEvent the flag is honored; if not, the CLI ignored it.
    /// </summary>
    [Fact]
    public async Task PluginDir_IsObserved_WhenPassedViaCliArgs()
    {
        var token = RequireToken();

        StageMinimalPlugin(PluginDir);

        // Confirm the plugin files are in place.
        Assert.True(File.Exists(
            Path.Combine(PluginDir, "iso-plugin", "plugin.json")));
        Assert.True(File.Exists(
            Path.Combine(PluginDir, "iso-plugin", "skills", "ping-skill", "SKILL.md")));

        await using var client = CreateIsolatedClient(
            configDir: ConfigDir, pluginDir: PluginDir, token);

        await client.StartAsync();

        await using var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model            = "gpt-4.1-nano",
            Streaming        = true,
            WorkingDirectory = WorkDir,
            InfiniteSessions = new InfiniteSessionConfig { Enabled = false },
            OnPermissionRequest = PermissionHandler.ApproveAll,
            // IMPORTANT: Do NOT set SkillDirectories here.
            // The only way the CLI can find the "ping-skill" is via
            // --plugin-dir.  If the flag is ignored the skill will not
            // be available and SkillInvokedEvent will never fire.
        });

        var idle = new TaskCompletionSource();
        var skillInvoked = new ConcurrentBag<string>();
        string assistantMessage = "";

        session.On(evt =>
        {
            switch (evt)
            {
                case SkillInvokedEvent si:
                    skillInvoked.Add(si.Data.Name ?? "<unknown>");
                    break;
                case AssistantMessageDeltaEvent delta:
                    assistantMessage += delta.Data.DeltaContent ?? "";
                    break;
                case SessionIdleEvent:
                    idle.TrySetResult();
                    break;
                case SessionErrorEvent err:
                    idle.TrySetException(
                        new Exception($"Session error: {err.Data.Message}"));
                    break;
            }
        });

        // Send "ping" – the only skill that would match is in our plugin-dir.
        await session.SendAsync(new MessageOptions { Prompt = "ping" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => idle.TrySetException(
            new TimeoutException("Session did not become idle within 60 s")));
        await idle.Task;

        Console.WriteLine($"  [assistant] {assistantMessage.Trim()}");
        Console.WriteLine($"  [skills]    {string.Join(", ", skillInvoked)}");

        // Primary assertion: the skill from --plugin-dir was invoked.
        Assert.True(skillInvoked.Any(s => s.Contains("ping", StringComparison.OrdinalIgnoreCase)),
            $"Expected 'ping-skill' from --plugin-dir to be invoked, but " +
            $"SkillInvokedEvent was only fired for: [{string.Join(", ", skillInvoked)}].  " +
            $"This means --plugin-dir is NOT observed by the CLI in ACP/SDK mode.");
    }

    /// <summary>
    /// Combined test: pass BOTH --config-dir and --plugin-dir, and verify
    /// both are observed simultaneously. This is the realistic scenario
    /// where callers want full isolation.
    /// </summary>
    [Fact]
    public async Task BothFlags_AreObserved_WhenPassedTogether()
    {
        var token = RequireToken();

        StageMinimalPlugin(PluginDir);

        await using var client = CreateIsolatedClient(
            configDir: ConfigDir, pluginDir: PluginDir, token);

        await client.StartAsync();

        await using var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model            = "gpt-4.1-nano",
            Streaming        = true,
            WorkingDirectory = WorkDir,
            InfiniteSessions = new InfiniteSessionConfig { Enabled = false },
            OnPermissionRequest = PermissionHandler.ApproveAll,
        });

        var idle = new TaskCompletionSource();
        var skillInvoked = new ConcurrentBag<string>();

        session.On(evt =>
        {
            switch (evt)
            {
                case SkillInvokedEvent si:
                    skillInvoked.Add(si.Data.Name ?? "<unknown>");
                    break;
                case SessionIdleEvent:
                    idle.TrySetResult();
                    break;
                case SessionErrorEvent err:
                    idle.TrySetException(
                        new Exception($"Session error: {err.Data.Message}"));
                    break;
            }
        });

        await session.SendAsync(new MessageOptions { Prompt = "ping" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => idle.TrySetException(
            new TimeoutException("Session did not become idle within 60 s")));
        await idle.Task;

        // ── config-dir ──
        var configFiles = Directory.Exists(ConfigDir)
            ? Directory.EnumerateFiles(ConfigDir, "*", SearchOption.AllDirectories).ToList()
            : [];
        Assert.True(configFiles.Count > 0,
            "--config-dir was not observed (no files written)");

        // ── plugin-dir ──
        Assert.True(skillInvoked.Any(s => s.Contains("ping", StringComparison.OrdinalIgnoreCase)),
            $"--plugin-dir was not observed (ping-skill not invoked; got: [{string.Join(", ", skillInvoked)}])");
    }

    /// <summary>
    /// Control test: when we set SessionConfig.ConfigDir (NOT the CLI flag),
    /// the session should write state there. This confirms the session-level
    /// property works and provides a baseline to compare against the
    /// CLI-level --config-dir flag.
    /// </summary>
    [Fact]
    public async Task SessionConfigDir_IsObserved_AsBaseline()
    {
        var token = RequireToken();
        var sessionConfigDir = Path.Combine(_testRoot, "session-config");
        Directory.CreateDirectory(sessionConfigDir);

        await using var client = CreateIsolatedClient(
            configDir: null, pluginDir: null, token);

        await client.StartAsync();

        await using var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model            = "gpt-4.1-nano",
            Streaming        = true,
            WorkingDirectory = WorkDir,
            ConfigDir        = sessionConfigDir,   // session-level property
            InfiniteSessions = new InfiniteSessionConfig { Enabled = false },
            OnPermissionRequest = PermissionHandler.ApproveAll,
        });

        var idle = new TaskCompletionSource();
        session.On(evt =>
        {
            if (evt is SessionIdleEvent) idle.TrySetResult();
            if (evt is SessionErrorEvent err)
                idle.TrySetException(new Exception($"Session error: {err.Data.Message}"));
        });

        await session.SendAsync(new MessageOptions { Prompt = "Say hello" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => idle.TrySetException(
            new TimeoutException("Session did not become idle within 60 s")));
        await idle.Task;

        var files = Directory.Exists(sessionConfigDir)
            ? Directory.EnumerateFiles(sessionConfigDir, "*", SearchOption.AllDirectories).ToList()
            : [];

        Console.WriteLine($"  [session-config-dir] {files.Count} file(s)");
        foreach (var f in files)
            Console.WriteLine($"    {Path.GetRelativePath(sessionConfigDir, f)}");

        Assert.True(files.Count > 0,
            "Even SessionConfig.ConfigDir did not cause files to be written – " +
            "check authentication and model availability.");
    }

    /// <summary>
    /// Control test: when we set SessionConfig.SkillDirectories (NOT the
    /// CLI --plugin-dir flag), skills should be discovered. This confirms
    /// the session-level property works.
    /// </summary>
    [Fact]
    public async Task SessionSkillDirectories_IsObserved_AsBaseline()
    {
        var token = RequireToken();

        // Stage the skill's parent (iso-plugin/skills/) so the SDK can
        // discover the ping-skill subdirectory.
        StageMinimalPlugin(PluginDir);
        var skillsPath = Path.Combine(PluginDir, "iso-plugin", "skills");

        await using var client = CreateIsolatedClient(
            configDir: ConfigDir, pluginDir: null, token);

        await client.StartAsync();

        await using var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model              = "gpt-4.1-nano",
            Streaming          = true,
            WorkingDirectory   = WorkDir,
            SkillDirectories   = [skillsPath],   // session-level property
            InfiniteSessions   = new InfiniteSessionConfig { Enabled = false },
            OnPermissionRequest = PermissionHandler.ApproveAll,
        });

        var idle = new TaskCompletionSource();
        var skillInvoked = new ConcurrentBag<string>();
        string assistantMessage = "";

        session.On(evt =>
        {
            switch (evt)
            {
                case SkillInvokedEvent si:
                    skillInvoked.Add(si.Data.Name ?? "<unknown>");
                    break;
                case AssistantMessageDeltaEvent delta:
                    assistantMessage += delta.Data.DeltaContent ?? "";
                    break;
                case SessionIdleEvent:
                    idle.TrySetResult();
                    break;
                case SessionErrorEvent err:
                    idle.TrySetException(
                        new Exception($"Session error: {err.Data.Message}"));
                    break;
            }
        });

        await session.SendAsync(new MessageOptions { Prompt = "ping" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        cts.Token.Register(() => idle.TrySetException(
            new TimeoutException("Session did not become idle within 60 s")));
        await idle.Task;

        Console.WriteLine($"  [assistant] {assistantMessage.Trim()}");
        Console.WriteLine($"  [skills]    {string.Join(", ", skillInvoked)}");

        Assert.True(skillInvoked.Any(s => s.Contains("ping", StringComparison.OrdinalIgnoreCase)),
            $"Even SessionConfig.SkillDirectories did not load ping-skill – " +
            $"check that skill staging is correct. Got: [{string.Join(", ", skillInvoked)}]");
    }
}
