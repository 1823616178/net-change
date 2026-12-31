using System.Text.RegularExpressions;
using NetModeChange.Models;

namespace NetModeChange.Services;

public static partial class AtResponseParser
{
    public static AtCommandResult ParseCommandResult(string command, string rawResponse)
    {
        var normalized = rawResponse.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var lines = new List<string>(rawLines.Length);
        var trimmedCmd = command.Trim();

        bool echoSkipped = false;
        bool isOk = false;
        bool isError = false;
        string? errorMessage = null;

        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!echoSkipped && line.Equals(trimmedCmd, StringComparison.OrdinalIgnoreCase))
            {
                echoSkipped = true;
                continue;
            }

            if (line.Equals("OK", StringComparison.OrdinalIgnoreCase))
            {
                isOk = true;
                continue;
            }

            if (IsErrorLine(line))
            {
                isError = true;
                errorMessage = line;
                continue;
            }

            lines.Add(line);
        }

        return new AtCommandResult(trimmedCmd, rawResponse, lines, isOk, isError, errorMessage);
    }

    public static bool HasTerminalLine(string accumulated) =>
        HasTerminalLine(accumulated.AsSpan());

    public static bool HasTerminalLine(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        int lineStart = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '\n' || span[i] == '\r')
            {
                if (i > lineStart)
                {
                    // Only treat a token as terminal if followed by CR/LF (complete line)
                    bool lineComplete = i < span.Length;
                    if (lineComplete)
                    {
                        var line = span.Slice(lineStart, i - lineStart).Trim();
                        if (line.Equals("OK", StringComparison.OrdinalIgnoreCase) || IsErrorLine(line))
                        {
                            return true;
                        }
                    }
                }
                lineStart = i + 1;
            }
        }

        return false;
    }

    private static bool IsErrorLine(ReadOnlySpan<char> line) =>
        line.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("+CME ERROR:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("+CMS ERROR:", StringComparison.OrdinalIgnoreCase)
        || line.Equals("COMMAND NOT SUPPORT", StringComparison.OrdinalIgnoreCase);

    public static (string Manufacturer, string Model, string Revision) ParseAti(IReadOnlyList<string> lines)
    {
        string manufacturer = string.Empty;
        string model = string.Empty;
        string revision = string.Empty;

        var plainLines = new List<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith("Revision:", StringComparison.OrdinalIgnoreCase))
            {
                revision = line["Revision:".Length..].Trim();
            }
            else if (!line.StartsWith('+') && !IsUnsolicitedBootLine(line))
            {
                plainLines.Add(line);
            }
        }

        if (plainLines.Count >= 1) manufacturer = plainLines[0];
        if (plainLines.Count >= 2) model = plainLines[1];
        if (string.IsNullOrEmpty(revision) && plainLines.Count >= 3) revision = plainLines[2];

        return (manufacturer, model, revision);
    }

    public static string? ParseRevision(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line)
                && !line.StartsWith('+')
                && !IsUnsolicitedBootLine(line))
            {
                return line;
            }
        }
        return null;
    }

    private static bool IsUnsolicitedBootLine(string line) =>
        line.Equals("RDY", StringComparison.OrdinalIgnoreCase)
        || line.Equals("APP RDY", StringComparison.OrdinalIgnoreCase)
        || line.Equals("PB DONE", StringComparison.OrdinalIgnoreCase)
        || line.Equals("SMS DONE", StringComparison.OrdinalIgnoreCase)
        || line.Equals("Call Ready", StringComparison.OrdinalIgnoreCase)
        || line.Equals("POWERED DOWN", StringComparison.OrdinalIgnoreCase);

    public static int? ParseUsbNetValue(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            var m = UsbNetValueRegex().Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int val))
            {
                return val;
            }
        }
        return null;
    }

    public static IReadOnlyList<int> ParseSupportedUsbNetModes(IReadOnlyList<string> lines)
    {
        var modes = new SortedSet<int>();
        foreach (var line in lines)
        {
            var m = UsbNetTestRegex().Match(line);
            if (!m.Success)
            {
                continue;
            }

            var content = m.Groups[1].Value;
            foreach (var token in content.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Contains('-'))
                {
                    var bounds = token.Split('-', StringSplitOptions.TrimEntries);
                    if (bounds.Length == 2
                        && int.TryParse(bounds[0], out int start)
                        && int.TryParse(bounds[1], out int end)
                        && end >= start
                        && end - start <= 16)
                    {
                        for (int i = start; i <= end; i++) modes.Add(i);
                    }
                }
                else if (int.TryParse(token, out int single))
                {
                    modes.Add(single);
                }
            }
        }

        return modes.ToList();
    }

    public static NetDevStatus? ParseNetDevCtl(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            var m = NetDevCtlRegex().Match(line);
            if (m.Success
                && int.TryParse(m.Groups[1].Value, out int op)
                && int.TryParse(m.Groups[2].Value, out int cid)
                && int.TryParse(m.Groups[3].Value, out int urc))
            {
                int state = 0;
                if (m.Groups[4].Success)
                {
                    int.TryParse(m.Groups[4].Value, out state);
                }
                return new NetDevStatus(op, cid, urc, state);
            }
        }
        return null;
    }

    public static string ParseSimStatus(AtCommandResult result)
    {
        foreach (var line in result.Lines)
        {
            var m = CpinRegex().Match(line);
            if (m.Success)
            {
                var status = m.Groups[1].Value.Trim().ToUpperInvariant();
                return status switch
                {
                    "READY" => "SIM 已就绪",
                    "SIM PIN" => "需要 SIM PIN",
                    "SIM PUK" => "需要 SIM PUK",
                    _ => status,
                };
            }
        }

        if (result.IsError && result.ErrorMessage is not null)
        {
            var err = result.ErrorMessage;
            if (err.Contains("SIM not inserted", StringComparison.OrdinalIgnoreCase))
            {
                return "未插 SIM 卡";
            }
            if (err.Contains("SIM failure", StringComparison.OrdinalIgnoreCase))
            {
                return "SIM 卡异常";
            }
            if (err.Contains("SIM busy", StringComparison.OrdinalIgnoreCase))
            {
                return "SIM 卡繁忙";
            }

            var codeMatch = CmeErrorCodeRegex().Match(err);
            if (codeMatch.Success && int.TryParse(codeMatch.Groups[1].Value, out int cmeCode))
            {
                return cmeCode switch
                {
                    10 => "未插 SIM 卡",
                    11 => "需要 SIM PIN",
                    12 => "需要 SIM PUK",
                    13 => "SIM 卡异常",
                    14 => "SIM 卡繁忙",
                    15 => "SIM 卡错误",
                    _ => $"SIM 异常 ({err})",
                };
            }

            return $"SIM 异常 ({err})";
        }

        return "未知";
    }

    [GeneratedRegex(@"\+QCFG:\s*""usbnet""\s*,\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex UsbNetValueRegex();

    [GeneratedRegex(@"\+QCFG:\s*""usbnet""\s*,\s*\(([^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex UsbNetTestRegex();

    [GeneratedRegex(@"\+QNETDEVCTL:\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)(?:\s*,\s*(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex NetDevCtlRegex();

    [GeneratedRegex(@"\+CPIN:\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CpinRegex();

    [GeneratedRegex(@"\+CME\s+ERROR:\s*(\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CmeErrorCodeRegex();
}
