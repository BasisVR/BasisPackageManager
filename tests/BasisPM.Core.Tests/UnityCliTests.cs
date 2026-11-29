using System.Runtime.InteropServices;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class UnityCliTests
{
    [Fact]
    public void Windows_looks_for_the_cli_in_local_app_data()
        => Assert.Equal(new[] { Path.Combine(@"C:\Users\u\AppData\Local", "Unity", "bin", "unity.exe") }, UnityHubService.CliCandidates(OSPlatform.Windows, @"C:\Users\u", @"C:\Users\u\AppData\Local"));

    [Fact]
    public void Linux_prefers_the_xdg_user_bin_then_the_package_install()
        => Assert.Equal(new[] { "/home/u/.local/bin/unity", "/home/u/.unity/bin/unity", "/usr/bin/unity", "/usr/local/bin/unity" }, UnityHubService.CliCandidates(OSPlatform.Linux, "/home/u/", ""));

    [Fact]
    public void macOS_prefers_the_unity_home_folder()
        => Assert.Equal("/Users/u/.unity/bin/unity", UnityHubService.CliCandidates(OSPlatform.OSX, "/Users/u", "")[0]);

    [Fact]
    public void Unity_cli_home_override_comes_first()
    {
        Assert.Equal(Path.Combine("/opt/ucli", "bin", "unity"), UnityHubService.CliCandidates(OSPlatform.Linux, "/home/u", "", "/opt/ucli")[0]);
        Assert.Equal(Path.Combine(@"D:\ucli", "bin", "unity.exe"), UnityHubService.CliCandidates(OSPlatform.Windows, @"C:\Users\u", @"C:\Users\u\AppData\Local", @"D:\ucli")[0]);
    }

    [Fact]
    public void Install_passes_version_changeset_architecture_and_modules()
    {
        var args = UnityHubService.CliInstallArguments("6000.7.0b11", "9a8d8be46479", new[] { "windows-il2cpp", "android" }, "x86_64");
        Assert.Equal(new[] { "install", "6000.7.0b11", "--changeset", "9a8d8be46479", "--architecture", "x86_64", "--module", "windows-il2cpp", "--module", "android", "--child-modules" }, args.Take(11));
        Assert.Contains("--non-interactive", args);
        Assert.Contains("--json", args);
        Assert.Contains("--accept-eula", args);
    }

    [Fact]
    public void Install_without_changeset_or_modules_lets_the_cli_resolve_it()
    {
        var args = UnityHubService.CliInstallArguments("6000.3.0f1", "", null, "arm64");
        Assert.DoesNotContain("--changeset", args);
        Assert.DoesNotContain("--module", args);
        Assert.DoesNotContain("--child-modules", args);
        Assert.Equal(new[] { "install", "6000.3.0f1", "--architecture", "arm64" }, args.Take(4));
    }

    [Fact]
    public void Install_modules_names_the_editor_version()
        => Assert.Equal(new[] { "install-modules", "--editor-version", "6000.5.2f1", "--architecture", "x86_64", "--module", "webgl", "--child-modules" },
            UnityHubService.CliInstallModulesArguments("6000.5.2f1", new[] { "webgl" }, "x86_64").Take(8));

    [Fact]
    public void Cli_errors_are_read_from_the_json_result()
    {
        const string json = "{\"success\":false,\"command\":\"install\",\"data\":null,\"errors\":[{\"code\":\"COMMAND_FAILED\",\"message\":\"Provided editor version does not match to any known Unity Editor versions.\"}],\"warnings\":[]}";
        Assert.Equal("Provided editor version does not match to any known Unity Editor versions.", UnityHubService.ParseCliError(json));
        Assert.Null(UnityHubService.ParseCliError("{\"success\":true,\"errors\":[]}"));
        Assert.Null(UnityHubService.ParseCliError("not json"));
    }

    [Fact]
    public void Cli_editor_list_is_parsed()
    {
        const string json = "{\"success\":true,\"command\":\"editors\",\"data\":[{\"version\":\"6000.7.0b11\",\"architecture\":\"x86_64\",\"location\":\"C:\\\\Program Files\\\\Unity\\\\Hub\\\\Editor\\\\6000.7.0b11\\\\Editor\\\\Unity.exe\"},{\"version\":\"\",\"location\":\"x\"}]}";
        var editors = UnityHubService.ParseCliEditors(json);
        var editor = Assert.Single(editors);
        Assert.Equal("6000.7.0b11", editor.Version);
        Assert.Equal(@"C:\Program Files\Unity\Hub\Editor\6000.7.0b11\Editor\Unity.exe", editor.Path);
        Assert.Equal("x86_64", editor.Architecture);
        Assert.Empty(UnityHubService.ParseCliEditors("garbage"));
    }

    [Fact]
    public void Hub_4_refusal_is_recognised()
    {
        Assert.True(UnityHubService.HubWantsCli("The native Unity Hub no longer runs these headless commands.\nThese Hub headless commands are replaced by the standalone Unity CLI:"));
        Assert.False(UnityHubService.HubWantsCli("Error: editor not found"));
    }

    [Fact]
    public void Last_error_line_prefers_stderr_tail()
    {
        Assert.Equal("err", UnityHubService.LastErrorLine("out first\nout last\n", "err\n"));
        Assert.Equal("out last", UnityHubService.LastErrorLine("out first\nout last\n", ""));
    }
}
