using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public sealed class PowerService(IProcessRunner runner, ILogService log) : IPowerService
{
    public async Task<ProcessResult> RebootNowAsync(bool toUefiFirmware, string? comment = null, CancellationToken ct = default)
    {
        string baseArgs = toUefiFirmware ? "/r /fw /t 0" : "/r /t 0";
        string args = string.IsNullOrWhiteSpace(comment)
            ? baseArgs
            : $"{baseArgs} /c \"{comment.Replace("\"", "'").Trim()}\"";

        log.Info("PowerService", $"Executing power transition: shutdown.exe {args}");
        return await runner.RunAsync("shutdown.exe", args, useOemCodePage: true, ct: ct).ConfigureAwait(false);
    }
}
