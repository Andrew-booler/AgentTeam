namespace AgentTeam.Integration.Tests;

/// <summary>
/// 测试用符号链接创建：无权限时显式失败并说明原因，不再用 catch-return 静默通过，
/// 以免关键路径逃逸用例在 Windows 上被无声跳过（Linux 上应始终实际执行）。
/// </summary>
internal static class SymbolicLinkSupport
{
    public static void CreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            Assert.Fail(
                $"无法创建目录符号链接（{exception.GetType().Name}: {exception.Message}）。"
                + "Windows 需开启开发者模式或以管理员身份运行；Linux 上出现该错误说明测试环境异常。");
        }
    }

    public static void CreateFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            Assert.Fail(
                $"无法创建文件符号链接（{exception.GetType().Name}: {exception.Message}）。"
                + "Windows 需开启开发者模式或以管理员身份运行；Linux 上出现该错误说明测试环境异常。");
        }
    }
}
