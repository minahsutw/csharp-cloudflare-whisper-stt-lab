using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// Cloudflare Workers AI offers two Whisper models. whisper-large-v3-turbo
// costs 46.63 Neurons per audio minute and the older whisper 41.14, against
// a free allocation of 10,000 Neurons per day. This program transcribes four
// synthetic Traditional Chinese clips (samples/, ground truth below) with
// the live API and measures character error rate (CER), latency and the
// actual Neurons charged (cf-ai-neurons response header). It also checks
// language auto-detection, initial_prompt, the older model, a noisy clip,
// and whether segments/VTT timestamps come back usable.
// Credentials come from environment variables; nothing real is hard-coded.

string accountId = Environment.GetEnvironmentVariable("ACCOUNT_ID") ?? "";
string token = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN") ?? "";
string samplesDir = Environment.GetEnvironmentVariable("SAMPLES_DIR") ?? "samples";
if (accountId.Length == 0 || token.Length == 0)
{
    Console.WriteLine("FAIL env ACCOUNT_ID / CLOUDFLARE_API_TOKEN not set");
    return 1;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
string baseUrl = $"https://api.cloudflare.com/client/v4/accounts/{accountId}/ai/run";

int pass = 0, fail = 0;
double totalNeurons = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name} {detail}");
    if (ok) pass++; else fail++;
}

// CER after removing punctuation/whitespace and lower-casing Latin letters.
// Number formatting (2026 vs 二零二六) still counts as error on purpose:
// that is what a downstream consumer of the transcript actually receives.
string Normalize(string s) => new(s.Where(c => char.IsLetterOrDigit(c))
    .Select(char.ToLowerInvariant).ToArray());
double Cer(string reference, string hypothesis)
{
    string r = Normalize(reference), h = Normalize(hypothesis);
    var d = new int[r.Length + 1, h.Length + 1];
    for (int i = 0; i <= r.Length; i++) d[i, 0] = i;
    for (int j = 0; j <= h.Length; j++) d[0, j] = j;
    for (int i = 1; i <= r.Length; i++)
        for (int j = 1; j <= h.Length; j++)
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                d[i - 1, j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
    return r.Length == 0 ? 0 : (double)d[r.Length, h.Length] / r.Length;
}

// language=zh does not guarantee Traditional Chinese output (see s1/s2), so
// CER is also measured after a small simplified->traditional character map.
// This subset is illustrative only; production code should use a full
// conversion table such as OpenCC.
var s2t = new Dictionary<char, char>
{
    ['点'] = '點', ['们'] = '們', ['车'] = '車', ['记'] = '記', ['证'] = '證',
    ['线'] = '線', ['这'] = '這', ['忆'] = '憶', ['级'] = '級', ['个'] = '個',
    ['里'] = '裡', ['么'] = '麼', ['为'] = '為', ['国'] = '國', ['时'] = '時',
    ['会'] = '會', ['来'] = '來', ['对'] = '對', ['开'] = '開', ['关'] = '關',
    ['门'] = '門', ['问'] = '問', ['题'] = '題', ['间'] = '間', ['还'] = '還',
    ['进'] = '進', ['远'] = '遠', ['运'] = '運', ['边'] = '邊', ['达'] = '達',
    ['选'] = '選', ['过'] = '過', ['语'] = '語', ['说'] = '說', ['读'] = '讀',
    ['写'] = '寫', ['听'] = '聽', ['现'] = '現', ['实'] = '實', ['应'] = '應',
    ['该'] = '該', ['让'] = '讓', ['给'] = '給', ['经'] = '經', ['后'] = '後', ['发'] = '發', ['长'] = '長', ['东'] = '東',
    ['台'] = '台', ['湾'] = '灣', ['电'] = '電', ['脑'] = '腦', ['网'] = '網',
    ['络'] = '絡', ['软'] = '軟', ['体'] = '體', ['数'] = '數', ['据'] = '據',
    ['库'] = '庫', ['储'] = '儲', ['费'] = '費', ['价'] = '價', ['钱'] = '錢',
    ['带'] = '帶', ['币'] = '幣', ['认'] = '認', ['识'] = '識',
};
string ToTraditional(string text) =>
    new(text.Select(c => s2t.TryGetValue(c, out var t) ? t : c).ToArray());

// Duration from the RIFF chunks (16 kHz mono 16-bit PCM in samples/).
double WavSeconds(byte[] wav)
{
    int sampleRate = BitConverter.ToInt32(wav, 24);
    int channels = BitConverter.ToInt16(wav, 22);
    int bits = BitConverter.ToInt16(wav, 34);
    int offset = 12;
    while (offset + 8 <= wav.Length)
    {
        string id = Encoding.ASCII.GetString(wav, offset, 4);
        int size = BitConverter.ToInt32(wav, offset + 4);
        if (id == "data") return size / (double)(sampleRate * channels * bits / 8);
        offset += 8 + size + (size % 2);
    }
    return 0;
}

async Task<Result> TranscribeAsync(string model, byte[] wav, object payload)
{
    var sw = Stopwatch.StartNew();
    using var content = new StringContent(
        JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
    using var resp = await http.PostAsync($"{baseUrl}/{model}", content);
    string body = await resp.Content.ReadAsStringAsync();
    sw.Stop();
    double neurons = resp.Headers.TryGetValues("cf-ai-neurons", out var v)
        && double.TryParse(string.Join(",", v), out var n) ? n : -1;
    if (neurons > 0) totalNeurons += neurons;
    if (!resp.IsSuccessStatusCode)
    {
        Console.WriteLine($"  http={(int)resp.StatusCode} body={body[..Math.Min(300, body.Length)]}");
        return new Result((int)resp.StatusCode, "", neurons, sw.ElapsedMilliseconds, 0, 0);
    }
    using var doc = JsonDocument.Parse(body);
    var result = doc.RootElement.GetProperty("result");
    string text = result.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
    int segments = result.TryGetProperty("segments", out var seg)
        && seg.ValueKind == JsonValueKind.Array ? seg.GetArrayLength() : 0;
    int vtt = result.TryGetProperty("vtt", out var vttEl)
        && vttEl.ValueKind == JsonValueKind.String ? (vttEl.GetString() ?? "").Length : 0;
    return new Result((int)resp.StatusCode, text.Trim(), neurons, sw.ElapsedMilliseconds, segments, vtt);
}

var clips = new (string Name, string File, string Truth)[]
{
    ("s1-general", "s1-general.wav", "今天早上九點半，我們在台北車站集合，記得帶身分證和充電線。"),
    ("s2-numbers", "s2-numbers.wav", "這台伺服器在2026年12月30日升級，記憶體從32 GB增加到64 GB，費用是新台幣12800元。"),
    ("s3-tech", "s3-tech.wav", "我用 C# 寫了一個 API，把 SQLite 資料庫部署到 Cloudflare Workers，效能比舊版快了百分之四十。"),
    ("s4-places", "s4-places.wav", "週末我們去台南吃牛肉湯，再到高雄駁二藝術特區看展覽，晚上搭高鐵回新竹。"),
};

// 1. turbo, language=zh, on all four clean clips.
const string Turbo = "@cf/openai/whisper-large-v3-turbo";
const double TurboRate = 46.63;   // Neurons per audio minute, official pricing
const double WhisperRate = 41.14;
Result? first = null;
foreach (var clip in clips)
{
    byte[] wav = await File.ReadAllBytesAsync(Path.Combine(samplesDir, clip.File));
    double seconds = WavSeconds(wav);
    var r = await TranscribeAsync(Turbo, wav, new
    {
        audio = Convert.ToBase64String(wav),
        language = "zh",
        task = "transcribe",
        vad_filter = true,
    });
    first ??= r;
    double cer = Cer(clip.Truth, r.Text);
    double cerT = Cer(clip.Truth, ToTraditional(r.Text));
    double expected = seconds / 60.0 * TurboRate;
    Console.WriteLine(
        $"{clip.Name} seconds={seconds:F2} http={r.Http} elapsed_ms={r.Ms} " +
        $"neurons={r.Neurons:F2} expected={expected:F2} cer={cer:F3} cer_traditional={cerT:F3} transcript=\"{r.Text}\"");
    Check(r.Http == 200 && cerT <= 0.20, $"{clip.Name}-turbo-zh", $"cer={cer:F3} cer_traditional={cerT:F3}");
    Check(Math.Abs(r.Neurons - expected) < 0.5, $"{clip.Name}-neurons",
        $"header={r.Neurons:F2} seconds*rate={expected:F2}");
}

// 2. Same places clip without language: auto-detection, script choice.
{
    byte[] wav = await File.ReadAllBytesAsync(Path.Combine(samplesDir, "s4-places.wav"));
    var r = await TranscribeAsync(Turbo, wav, new
    {
        audio = Convert.ToBase64String(wav),
        task = "transcribe",
        vad_filter = true,
    });
    double cer = Cer(clips[3].Truth, r.Text);
    Console.WriteLine($"s4-auto http={r.Http} elapsed_ms={r.Ms} neurons={r.Neurons:F2} cer={cer:F3} transcript=\"{r.Text}\"");
    Check(r.Http == 200 && r.Text.Length > 0, "s4-auto-detect", $"cer={cer:F3}");
}

// 3. Tech clip with an initial_prompt naming the proper nouns.
{
    byte[] wav = await File.ReadAllBytesAsync(Path.Combine(samplesDir, "s3-tech.wav"));
    var r = await TranscribeAsync(Turbo, wav, new
    {
        audio = Convert.ToBase64String(wav),
        language = "zh",
        task = "transcribe",
        vad_filter = true,
        initial_prompt = "以下是繁體中文技術討論，包含 C#、API、SQLite、Cloudflare Workers。",
    });
    double cer = Cer(clips[2].Truth, r.Text);
    Console.WriteLine($"s3-prompt http={r.Http} elapsed_ms={r.Ms} neurons={r.Neurons:F2} cer={cer:F3} transcript=\"{r.Text}\"");
    Check(r.Http == 200 && cer <= 0.20, "s3-initial-prompt", $"cer={cer:F3}");
}

// 4. Older whisper model on the tech clip. Its REST input is a byte array,
//    not base64, unlike turbo.
{
    byte[] wav = await File.ReadAllBytesAsync(Path.Combine(samplesDir, "s3-tech.wav"));
    double seconds = WavSeconds(wav);
    var r = await TranscribeAsync("@cf/openai/whisper", wav, new
    {
        audio = wav.Select(b => (int)b).ToArray(),
    });
    double cer = Cer(clips[2].Truth, r.Text);
    double expected = seconds / 60.0 * WhisperRate;
    Console.WriteLine(
        $"s3-whisper-old seconds={seconds:F2} http={r.Http} elapsed_ms={r.Ms} " +
        $"neurons={r.Neurons:F2} expected={expected:F2} cer={cer:F3} transcript=\"{r.Text}\"");
    Check(r.Http == 200 && r.Text.Length > 0, "s3-whisper-old", $"cer={cer:F3}");
}

// 5. General clip with white noise mixed in (ffmpeg anoisesrc, amplitude
//    0.06 against speech peaking near full scale; roughly 10 dB SNR).
{
    byte[] wav = await File.ReadAllBytesAsync(Path.Combine(samplesDir, "s1-noisy.wav"));
    var r = await TranscribeAsync(Turbo, wav, new
    {
        audio = Convert.ToBase64String(wav),
        language = "zh",
        task = "transcribe",
        vad_filter = true,
    });
    double cer = Cer(clips[0].Truth, r.Text);
    double cerT = Cer(clips[0].Truth, ToTraditional(r.Text));
    Console.WriteLine($"s1-noisy http={r.Http} elapsed_ms={r.Ms} neurons={r.Neurons:F2} cer={cer:F3} cer_traditional={cerT:F3} transcript=\"{r.Text}\"");
    Check(r.Http == 200 && cerT <= 0.20, "s1-noisy", $"cer={cer:F3} cer_traditional={cerT:F3}");
}

// 6. Timestamps from the first turbo call.
Console.WriteLine($"timestamps segments={first!.Segments} vtt_chars={first.VttLength}");
Check(first.Segments > 0 && first.VttLength > 0, "segments-vtt",
    $"segments={first.Segments} vtt_chars={first.VttLength}");

Console.WriteLine(
    $"free_day turbo_minutes={10_000 / TurboRate:F1} whisper_minutes={10_000 / WhisperRate:F1} " +
    $"this_run_neurons={totalNeurons:F2}");
Console.WriteLine($"summary pass={pass} fail={fail}");
return fail == 0 ? 0 : 1;

record Result(int Http, string Text, double Neurons, long Ms, int Segments, int VttLength);

