# [C#] Cloudflare free Whisper, about 214 minutes a day: accurate Traditional Chinese, but Simplified output is on you

![cover](assets/cover.png)

`@cf/openai/whisper-large-v3-turbo` on Workers AI costs 46.63 Neurons per audio minute, so the free 10,000 Neurons per day works out to roughly 214 minutes. I wanted to check how usable it is for Traditional Chinese: accuracy, whether the output script is Traditional or Simplified, proper nouns and mixed Chinese/English, and whether billing really is linear in audio seconds. The four test clips in `samples/` are synthetic speech (gTTS zh-TW, 16 kHz WAV) reading self-written scripts, so CER will look better than with real recordings; credentials come only from environment variables.

## Results

Raw CER on the four clean clips (general, numbers, technical mixed-language, Taiwan place names) was 0.385, 0.348, 0.135 and 0.062, but the first two are script problems, not hearing problems: with `language=zh`, s1 came back entirely in Simplified Chinese and s2 was mixed. After a simplified-to-traditional character mapping, CER dropped to 0.077 and 0.196; s3 and s4 were already Traditional. For Taiwan use, script conversion in post-processing is not optional, and production code should use a full table such as OpenCC; the subset in the program only demonstrates the measurement. An `initial_prompt` naming Traditional Chinese and the proper nouns did not change s3 CER at all (0.135), only its punctuation, and auto-detection without `language` produced identical output to `language=zh` on s4.

Real mishearings cluster on mixed language: C# became "C型號" both times (the initial_prompt spelling it out did not help), GB became "級位元祖", 駁二 became "博二", and 百分之四十 came out as 40%. Full English words such as SQLite, API and Cloudflare Workers were all correct. The older `@cf/openai/whisper` (41.14 Neurons/minute) scored CER 0.250 on the same s3 clip, hearing SQLite as "SPU Lite" and Cloudflare as "Clawflare"; it is 12% cheaper and clearly worse, so my call is to use turbo. Adding white noise to s1 raised converted CER from 0.077 to 0.115, one extra wrong character, under synthetic-speech-plus-noise conditions; real room noise was not measured here.

On billing, the `cf-ai-neurons` header matched audio seconds times the official rate on every turbo call (9.77s → 7.59, 18.86s → 14.66, 14.06s → 10.93, 11.42s → 8.88) with no fixed overhead; the older model showed 9.60 against a formula value of 9.64. Official prices: 10,000 free Neurons per day resetting at 00:00 UTC, overage US$0.011 per 1,000 Neurons, and both whisper-large-v3-turbo and whisper listed at US$0.0005 per audio minute (46.63 and 41.14 Neurons). That is about 214 free minutes a day on turbo, 243 on the older model, and roughly US$0.031 per hour beyond the free tier. Latency ranged from 1.2 to 4.3 seconds for 9.8–18.9 second clips; segments returned a single segment with a 661-character VTT, so subtitle timing exists but is coarse, and word-level timestamps were not verified.

## Code

Environment: .NET SDK 11.0.101, TargetFramework net11.0, project in `src/WhisperSttLab`, clips in `samples/`.

```csharp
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
```

## Actual output

```text
s1-general seconds=9.77 http=200 elapsed_ms=3552 neurons=7.59 expected=7.59 cer=0.385 cer_traditional=0.077 transcript="今天早上9点半,我们在台北车站集合,记得带身份证和充电线。"
PASS s1-general-turbo-zh cer=0.385 cer_traditional=0.077
PASS s1-general-neurons header=7.59 seconds*rate=7.59
s2-numbers seconds=18.86 http=200 elapsed_ms=2449 neurons=14.66 expected=14.66 cer=0.348 cer_traditional=0.196 transcript="这台伺服器在2026年12月30日升级 记忆体从32级位元祖增加到64级位元祖 费用是新台币12800元"
PASS s2-numbers-turbo-zh cer=0.348 cer_traditional=0.196
PASS s2-numbers-neurons header=14.66 seconds*rate=14.66
s3-tech seconds=14.06 http=200 elapsed_ms=1207 neurons=10.93 expected=10.93 cer=0.135 cer_traditional=0.135 transcript="我用C型號寫了一個API 把SQLite資料庫部署到Cloudflare Workers 效能比舊版快了40%"
PASS s3-tech-turbo-zh cer=0.135 cer_traditional=0.135
PASS s3-tech-neurons header=10.93 seconds*rate=10.93
s4-places seconds=11.42 http=200 elapsed_ms=2394 neurons=8.88 expected=8.88 cer=0.062 cer_traditional=0.062 transcript="周末我們去台南吃牛肉湯 再到高雄博二藝術特區看展覽 晚上搭高鐵回新竹"
PASS s4-places-turbo-zh cer=0.062 cer_traditional=0.062
PASS s4-places-neurons header=8.88 seconds*rate=8.88
s4-auto http=200 elapsed_ms=2869 neurons=8.88 cer=0.062 transcript="周末我們去台南吃牛肉湯 再到高雄博二藝術特區看展覽 晚上搭高鐵回新竹"
PASS s4-auto-detect cer=0.062
s3-prompt http=200 elapsed_ms=3994 neurons=10.93 cer=0.135 transcript="我用C型號寫了一個API,把SQLite資料庫部署到Cloudflare Workers。效能比舊版快了40%。"
PASS s3-initial-prompt cer=0.135
s3-whisper-old seconds=14.06 http=200 elapsed_ms=3912 neurons=9.60 expected=9.64 cer=0.250 transcript="我用C警號寫了一個API,把SPU Lite資料庫部署到Clawflare Workers,效能比就版快了40%"
PASS s3-whisper-old cer=0.250
s1-noisy http=200 elapsed_ms=4270 neurons=7.59 cer=0.423 cer_traditional=0.115 transcript="今天早上9点半,我们在台北车站集合,记得带身份证和通电线。"
PASS s1-noisy cer=0.423 cer_traditional=0.115
timestamps segments=1 vtt_chars=661
PASS segments-vtt segments=1 vtt_chars=661
free_day turbo_minutes=214.5 whisper_minutes=243.1 this_run_neurons=79.06
summary pass=13 fail=0
```

## Reference

- Cloudflare Workers AI pricing (checked 2026-12-30): https://developers.cloudflare.com/workers-ai/platform/pricing/
- whisper-large-v3-turbo model page: https://developers.cloudflare.com/workers-ai/models/whisper-large-v3-turbo/

Three and a half free hours a day is more than personal notes or meeting recordings will use; the real cost sits in post-processing — script conversion, proper-noun correction (symbol-like terms such as C# are especially likely to be heard as Chinese words), and chunk seams on long audio — none of which this run measured, pending real recorded material.
