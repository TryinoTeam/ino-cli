using System.Text.Json.Nodes;
using Ino.Cli;

namespace Ino.Cli.Tests;

public class AgentSetupTests
{
    static string Temp(string name) => Directory.CreateTempSubdirectory(name).FullName;

    [Fact]
    public void Cursor_keeps_other_servers_and_the_users_env_and_keeps_the_first_backup()
    {
        var home = Temp("ino-home");
        var path = Path.Combine(home, ".cursor", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = "{\"mcpServers\":{\"other\":{\"command\":\"x\"},\"ino\":{\"command\":\"old\",\"env\":{\"INO_WEBHOOK_SECRET\":\"keep-me\"}}},\"theme\":\"dark\"}";
        File.WriteAllText(path, original);
        var s = new AgentSetup(home, home);
        Assert.True(s.RegisterServer("cursor", "dev", dryRun: false).Changed);
        var doc = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("x", doc["mcpServers"]!["other"]!["command"]!.ToString());
        Assert.Equal("dark", doc["theme"]!.ToString());
        Assert.Equal("keep-me", doc["mcpServers"]!["ino"]!["env"]!["INO_WEBHOOK_SECRET"]!.ToString());
        var args = doc["mcpServers"]!["ino"]!["args"]!.AsArray().Select(a => a!.ToString()).ToList();
        Assert.Equal(["mcp", "serve", "--profile", "dev", "--toolsets", "dev,integration"], args.TakeLast(6));
        Assert.DoesNotContain("--allow-writes", args);
        Assert.True(Path.IsPathRooted(doc["mcpServers"]!["ino"]!["command"]!.ToString()));
        Assert.False(s.RegisterServer("cursor", "dev", dryRun: false).Changed);
        s.RegisterServer("cursor", "other-profile", dryRun: false);
        Assert.Equal(original, File.ReadAllText(path + ".bak"));            // the user's original survives repeated runs
    }

    [Fact]
    public void A_file_with_comments_is_not_rewritten()
    {
        var home = Temp("ino-home");
        var path = Path.Combine(home, ".cursor", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ // my servers\n \"mcpServers\": {} }");
        var e = Assert.Throws<CliException>(() => new AgentSetup(home, home).RegisterServer("cursor", "dev", false));
        Assert.Equal("CLIENT_CONFIG_HAS_COMMENTS", e.Code);
        Assert.Contains("\"ino\"", e.Message);
        Assert.Equal("{ // my servers\n \"mcpServers\": {} }", File.ReadAllText(path));
    }

    [Fact]
    public void Symbolic_links_inside_a_project_are_refused()
    {
        var proj = Temp("ino-proj");
        Directory.CreateDirectory(Path.Combine(proj, ".git"));
        var outside = Path.Combine(Temp("ino-outside"), "victim.txt");
        File.WriteAllText(outside, "precious");
        Directory.CreateDirectory(Path.Combine(proj, ".claude", "skills", "ino-webhooks"));
        File.CreateSymbolicLink(Path.Combine(proj, ".claude", "skills", "ino-webhooks", "SKILL.md"), outside);
        var e = Assert.Throws<CliException>(() => new AgentSetup(proj, proj).InstallSkills("local", dryRun: false));
        Assert.Equal("SYMLINK_REFUSED", e.Code);
        Assert.Equal("precious", File.ReadAllText(outside));

        var proj2 = Temp("ino-proj");
        Directory.CreateDirectory(Path.Combine(proj2, ".git"));
        Directory.CreateSymbolicLink(Path.Combine(proj2, ".vscode"), Path.GetDirectoryName(outside)!);
        Assert.Equal("SYMLINK_REFUSED", Assert.Throws<CliException>(() => new AgentSetup(proj2, proj2).RegisterServer("vscode", "dev", false)).Code);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(outside)!, "mcp.json")));
    }

    [Fact]
    public void Remote_registers_the_proxy_with_the_profile_and_no_channel_key()
    {
        var home = Temp("ino-home");
        var s = new AgentSetup(home, home);
        var args = s.ServerEntry("dev", false, out _, remote: true)["args"]!.AsArray().Select(a => a!.ToString()).ToList();
        Assert.Equal(["mcp", "proxy", "--profile", "dev"], args.TakeLast(4));
        Assert.DoesNotContain("serve", args);
        Assert.Contains("mcp proxy --profile dev", s.RegisterServer("claude-code", "dev", dryRun: true, remote: true).Detail.Replace("\"", "").Replace(",", " "));
    }

    [Fact]
    public void Dry_run_changes_nothing()
    {
        var home = Temp("ino-home");
        var s = new AgentSetup(home, home);
        Assert.True(s.RegisterServer("claude-desktop", "dev", dryRun: true).Changed);
        Assert.All(s.InstallSkills("global", dryRun: true), x => Assert.True(x.Changed));
        Assert.Contains("add-json --scope user ino", s.RegisterServer("claude-code", "dev", dryRun: true).Detail);
        Assert.Empty(Directory.EnumerateFileSystemEntries(home));
    }

    [Fact]
    public void Claude_code_is_registered_at_user_scope_with_claude_itself()
    {
        var dir = Temp("ino-proj");
        var calls = new List<string[]>();
        var s = new AgentSetup(dir, dir, (f, a) => { calls.Add([f, .. a]); return 0; });
        s.RegisterServer("claude-code", "dev", dryRun: false);
        var call = Assert.Single(calls);
        Assert.Equal(["claude", "mcp", "add-json", "--scope", "user", "ino"], call.Take(6));
        Assert.Contains("\"--profile\",\"dev\"", call[6]);
        Assert.False(File.Exists(Path.Combine(dir, ".mcp.json")));
    }

    [Fact]
    public void Claude_code_without_the_claude_command_fails_the_step_and_shows_the_command_instead_of_stopping()
    {
        var dir = Temp("ino-proj");
        var s = new AgentSetup(dir, dir, (_, _) => throw new System.ComponentModel.Win32Exception(2));
        var step = s.RegisterServer("claude-code", "dev", dryRun: false, remote: true);
        Assert.True(step.Failed);
        Assert.False(step.Changed);
        Assert.Contains("claude mcp add-json --scope user ino", step.Detail);
        Assert.NotEmpty(s.InstallSkills("local", dryRun: false));      // the skills still go in (E2E TR finding 1)
        Assert.True(File.Exists(Path.Combine(dir, ".claude", "skills", "ino-setup", "SKILL.md")));
    }

    [Fact]
    public void Claude_code_with_the_same_entry_already_registered_is_unchanged_and_another_is_replaced()     // E2E TR re-test 1
    {
        var dir = Temp("ino-proj");
        var calls = new List<string>();
        var s = new AgentSetup(dir, dir, (f, a) => { calls.Add(string.Join(' ', a.Take(2))); return 0; });
        var entry = s.ServerEntry("dev", false, out _, remote: true);
        File.WriteAllText(Path.Combine(dir, ".claude.json"), new JsonObject { ["mcpServers"] = new JsonObject { ["ino"] = entry.DeepClone() } }.ToJsonString());
        var same = s.RegisterServer("claude-code", "dev", dryRun: false, remote: true);
        Assert.False(same.Changed || same.Failed);
        Assert.Empty(calls);

        var dry = s.RegisterServer("claude-code", "other", dryRun: true, remote: true);
        Assert.StartsWith("replaces the existing ino entry", dry.Detail);
        Assert.DoesNotContain("claude claude", dry.Detail);
        s.RegisterServer("claude-code", "other", dryRun: false, remote: true);
        Assert.Equal(["mcp remove", "mcp add-json"], calls);
    }

    [Fact]
    public void Claude_code_failing_add_json_is_a_failed_step_not_an_exception()
    {
        var dir = Temp("ino-proj");
        var step = new AgentSetup(dir, dir, (_, _) => 1).RegisterServer("claude-code", "dev", dryRun: false);
        Assert.True(step.Failed);
        Assert.Contains("claude mcp remove --scope user ino", step.Detail);
    }

    [Fact]
    public void Vscode_shape_project_root_and_skills_with_front_matter()
    {
        var proj = Temp("ino-proj");
        Directory.CreateDirectory(Path.Combine(proj, ".git"));
        var sub = Directory.CreateDirectory(Path.Combine(proj, "src", "shop")).FullName;
        var s = new AgentSetup(proj, sub);
        s.RegisterServer("vscode", "dev", dryRun: false);
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(proj, ".vscode", "mcp.json")))!;   // at the project root, not in the subfolder
        Assert.Equal("stdio", doc["servers"]!["ino"]!["type"]!.ToString());
        var skills = s.InstallSkills("local", dryRun: false);
        Assert.Equal(["ino-connector-author", "ino-debug-integration", "ino-integrate-ecommerce", "ino-setup", "ino-webhooks"], skills.Select(x => x.Detail).Order(StringComparer.Ordinal));
        foreach (var x in skills)
        {
            Assert.StartsWith(Path.Combine(proj, ".claude", "skills"), x.Target);
            var text = File.ReadAllText(x.Target);
            Assert.StartsWith("---\nname: " + x.Detail + "\ndescription: ", text);
            Assert.DoesNotMatch(@"\bik_[A-Za-z0-9_]{8,}|whsec_[A-Za-z0-9+/=]{16,}", text);
        }
    }

    [Fact]
    public void Broken_or_odd_client_files_are_not_overwritten()
    {
        var home = Temp("ino-home");
        var path = Path.Combine(home, ".cursor", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        foreach (var text in new[] { "not json", "{\"mcpServers\": []}", "{\"a\":1,\"a\":2}" })
        {
            File.WriteAllText(path, text);
            Assert.Equal(ExitCodes.Usage, Assert.Throws<CliException>(() => new AgentSetup(home, home).RegisterServer("cursor", "dev", false)).ExitCode);
            Assert.Equal(text, File.ReadAllText(path));
        }
    }
}
