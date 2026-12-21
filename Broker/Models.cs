using System.Runtime.InteropServices;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
namespace ZapretUI.Services;

// The service uses only the data needed by the shared, built-in rule compiler.
public sealed class StrategyItem
{
    internal StrategyStore.Rules? Profile { get; init; }
    public AdaptivePlan? Plan { get; init; }
    public bool IsPersonal => Plan!=null;
    public string Name { get; init; }="";
    public string IndexText { get; set; }="";
    public string Description { get; init; }="";
    public string ShortCode => Name.Split('·')[0].Trim();
    public string[] Args { get; init; }=[];
}
internal static class UiText
{
    internal static bool English => false;
    internal static string Get(string value) => value;
    internal static string Format(string value) => value;
}
internal static class AiServices
{
    internal sealed class ConfigError(string message) : IOException(message);
}
