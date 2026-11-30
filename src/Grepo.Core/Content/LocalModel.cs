using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Grepo.Core.Content;

/// <summary>
/// One-sentence purposes written by a language model running on this machine (owner 2026-11-29: "Option A if possible.
/// Else B ... a 'low bandwidth background process when the GPU is available'"). Ollama on 127.0.0.1 only: nothing leaves
/// the machine. It is given names and labels (file, folder, sheet names, column headers, input/result labels), never
/// cell values, and asked for "Calculates…", "Tracks…", "Lists…". Runs only while the GPU is idle.
/// </summary>
public sealed partial class LocalModel
{
    public const string Endpoint = "http://127.0.0.1:11434";
    /// <summary>Preferred models, first installed wins (GREPO_AI_MODEL overrides): small and fast is enough for one sentence.</summary>
    public static readonly string[] Preferred = { "qwen3.5:9b", "qwen2.5:14b", "qwen3.5:4b", "hermes3:8b", "gpt-oss:20b" };
    public const double GpuBusyAbove = 25;                    // % utilisation of any GPU

    private static readonly HttpClient Http = new() { BaseAddress = new Uri(Endpoint), Timeout = TimeSpan.FromMinutes(3) };
    public string Model { get; }

    private LocalModel(string model) => Model = model;

    /// <summary>The local model to use, or null with why not (Ollama not running, no suitable model installed).</summary>
    public static async Task<(LocalModel? Model, string? Why)> LocateAsync(CancellationToken ct = default)
    {
        try
        {
            var tags = await Http.GetFromJsonAsync<JsonElement>("/api/tags", ct);
            var installed = tags.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var wanted = Environment.GetEnvironmentVariable("GREPO_AI_MODEL");
            var pick = wanted != null ? (installed.Contains(wanted) ? wanted : null) : Preferred.FirstOrDefault(installed.Contains);
            return pick == null ? (null, wanted != null ? $"model {wanted} is not installed in Ollama" : "none of the preferred models is installed in Ollama")
                : (new LocalModel(pick), null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, "Ollama is not running on this machine (" + e.GetType().Name + ")");
        }
    }

    /// <summary>
    /// True when no GPU is busy (nvidia-smi, two samples a second apart): the summaries are a guest on the GPU and leave
    /// the moment anyone else uses it. No nvidia-smi: not idle (never run blind on a machine we cannot see).
    /// </summary>
    public static async Task<bool> GpuIdleAsync(CancellationToken ct = default)
    {
        for (int i = 0; i < 2; i++)
        {
            var busy = await MaxGpuUtilisationAsync(ct);
            if (busy is null || busy > GpuBusyAbove) return false;
            if (i == 0) await Task.Delay(1000, ct);
        }
        return true;
    }

    private static async Task<double?> MaxGpuUtilisationAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=utilization.gpu --format=csv,noheader,nounits")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var o = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var vals = o.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => double.TryParse(l.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (double?)null).ToList();
            return vals.Count == 0 || vals.Any(v => v == null) ? null : vals.Max();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>A different model loaded in Ollama means another program (e.g. AgentLab) is using it: grepo waits.</summary>
    public async Task<string?> OtherModelLoadedAsync(CancellationToken ct = default)
    {
        try
        {
            var ps = await Http.GetFromJsonAsync<JsonElement>("/api/ps", ct);
            return ps.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString())
                .FirstOrDefault(n => n != null && !n.Equals(Model, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException) { return null; }
    }

    /// <summary>
    /// One sentence for what a spreadsheet is for, from its names and labels; null when the model cannot tell
    /// ("Unclear") or answers with something that is not a sentence about the file.
    /// </summary>
    public async Task<string?> SpreadsheetPurposeAsync(string facts, CancellationToken ct = default)
    {
        var prompt = "In one sentence of at most 15 words, starting with a verb (Calculates, Tracks, Lists, Compares, Records, " +
                     "Summarizes...), say what this Excel workbook is for. Use only the facts below. Do not mention the file name, " +
                     "its format or row counts. Reply 'Unclear' if you cannot tell.\n" + facts;
        using var resp = await Http.PostAsJsonAsync("/api/generate", new
        {
            model = Model, prompt, stream = false, think = false, keep_alive = "5m",
            options = new { temperature = 0.1, num_predict = 60 },
        }, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return Clean(body.TryGetProperty("response", out var r) ? r.GetString() : null);
    }

    /// <summary>The sentence alone: no reasoning tags, quotes or trailing chatter; null for "Unclear" or a non-answer.</summary>
    public static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = Think().Replace(text, "").Trim().Trim('"', '\'', '*', ' ');
        t = t.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        if (t.Length < 12 || t.Length > 200 || t.StartsWith("unclear", StringComparison.OrdinalIgnoreCase) || !char.IsUpper(t[0])) return null;
        return t.EndsWith('.') ? t : t + ".";
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)] private static partial Regex Think();
}
