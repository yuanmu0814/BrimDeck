namespace BrimDeck.Core;

// What the system monitor page's drawn parts say to a screen reader, where the words depend on whether there is a reading, kept apart
// from the controls that draw them so the wording is checked on its own.
public static class MonitorSpeech
{
    // The collapsed row's traffic downloaded or uploaded over its period ("已下载 202 MB（7 天）"); empty for a total not read yet.
    public static string StripTotal(bool download, double? total, TrafficPeriod period, bool estimated = false) => total is { } bytes
        ? (download ? Loc.T("已下载 ", "Downloaded ") : Loc.T("已上传 ", "Uploaded ")) + MonitorFormat.Traffic(bytes, estimated)
            + (TrafficPeriods.Name(period) is var name ? Loc.T($"（{name}）", $" ({name})") : "")
        : "";

    public static string Estimate(bool download, double? total, double estimated)
    {
        if (estimated <= 0 || total is not { } bytes) return "";
        var part = MonitorFormat.Total(estimated).Text;
        var counted = MonitorFormat.Total(bytes - estimated).Text;
        return Environment.NewLine + (download ? Loc.T("下载", "Download") : Loc.T("上传", "Upload"))
            + Loc.T($" · 估算 {part} + 网卡累计 {counted}", $" · Estimated {part} + adapter count {counted}");
    }

    // The large GPU block, named as the block it is so it never reads the same as the small GPU figure beside the main gauge that does
    // the same thing: "GPU 占用块：占用 12% · 显存 18%，切换为以 GPU 为主". usage: 0 to 1, or null while the adapter has no reading,
    // when it says what the tooltip's first line says (note: "暂无读数：…") and never a usage of zero; vram: the memory line, if drawn.
    public static string GpuBlock(double? usage, double? vram, string note, string action)
    {
        string head = Loc.T("GPU 占用块：", "GPU block: ");
        string body = usage is { } used
            ? Loc.T("占用 ", "usage ") + MonitorFormat.Percent(used) + "%" + (vram is { } memory ? Loc.T(" · 显存 ", " · VRAM ") + MonitorFormat.Percent(memory) + "%" : "")
            : note.Length > 0 ? note : Loc.T("暂无读数", "No reading");
        return head + body + (action.Length > 0 ? Loc.T("，", ", ") + action : "");
    }

    // The collapsed row's GPU: its usage and, when the row shows the graphics memory, the share of it in use ("GPU 12%，显存 18%").
    public static string StripGpu(double usage, double? vram) =>
        "GPU " + MonitorFormat.Percent(usage) + "%" + (vram is { } memory ? Loc.T("，显存 ", ", VRAM ") + MonitorFormat.Percent(memory) + "%" : "");
}
