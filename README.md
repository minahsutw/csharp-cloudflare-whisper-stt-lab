# [C#] Cloudflare 免費 Whisper 每天約 214 分鐘: 繁中轉錄準，但簡體輸出要自己轉

![cover](assets/cover.png)

Workers AI 的 `@cf/openai/whisper-large-v3-turbo` 是 46.63 Neurons/音訊分鐘，每日免費 10,000 Neurons 換算約 214 分鐘。我想確認的是繁體中文的實際可用性：準確率、輸出到底是繁體還是簡體、專有名詞與中英混雜的表現，以及計費是否真的按音訊秒數線性計算。測試音檔是四段自創稿以合成語音（gTTS zh-TW）產生的 16 kHz WAV，放在 `samples/`，CER 會比真人錄音樂觀；憑證只從環境變數讀取。

測試音檔可以直接點開聽（MP3 版，與 `samples/` 內的 WAV 同內容）：[s1 一般句](samples/s1-general.mp3)、[s2 數字](samples/s2-numbers.mp3)、[s3 技術中英混雜](samples/s3-tech.mp3)、[s4 台灣地名](samples/s4-places.mp3)。

**s1 一般句**

[s1-general.mp3](https://github.com/user-attachments/files/37039366/s1-general.mp3)



https://github.com/user-attachments/assets/536ad491-d2b0-466a-8971-7190f370a12a


**s2 數字**

[s2-numbers.mp3](https://github.com/user-attachments/files/37039398/s2-numbers.mp3)



https://github.com/user-attachments/assets/7ca84cf3-85db-441f-b869-f848be978b2b



**s3 技術中英混雜**

[s3-tech.mp3](https://github.com/user-attachments/files/37039430/s3-tech.mp3)



https://github.com/user-attachments/assets/00a1d58c-66a1-4c99-923e-944fbe862f66


**s4 台灣地名**

[s4-places.mp3](https://github.com/user-attachments/files/37039446/s4-places.mp3)



https://github.com/user-attachments/assets/b3a7b1e2-b5eb-45d0-8dec-b71df23545ed



## 結果

四段乾淨音檔（一般句、數字、技術中英混雜、台灣地名）的原始 CER 分別是 0.385、0.348、0.135、0.062，但前兩段的高 CER 幾乎全是字體問題，不是聽錯：`language=zh` 的 s1 輸出整段簡體（"今天早上9点半,我们在台北车站集合,记得带身份证和充电线。"），s2 也混了簡體。加一層簡轉繁對照後 CER 降到 0.077 與 0.196；s3、s4 本來就輸出繁體。也就是說，台灣場景用這個 API，後處理的簡繁轉換不是可選項，是必備管線，正式環境應接 OpenCC 這類完整對照表，程式裡的子集只是示範量測方法。`initial_prompt` 寫明繁體中文與專有名詞後，s3 的 CER 完全沒變（0.135），只改善了標點；不指定 language 的自動偵測與指定 zh 在 s4 得到一模一樣的結果。

真正的聽錯集中在中英混雜：C# 兩次都被聽成 "C型號"（initial_prompt 明寫 C# 也沒救回來），GB 被聽成 "級位元祖"，駁二變 "博二"，百分之四十輸出成 40%。SQLite、API、Cloudflare Workers 這類完整英文詞反而都正確。舊模型 `@cf/openai/whisper`（41.14 Neurons/分鐘）同一段 s3 的 CER 是 0.250，SQLite 聽成 "SPU Lite"、Cloudflare 聽成 "Clawflare"，便宜 12% 但品質差距明顯，我的判斷是直接用 turbo。s1 混入白噪音後 CER（轉繁後）從 0.077 升到 0.115，只多錯一個字（充電線變通電線），合成語音加噪音的條件下還算耐噪，真人環境音的表現這次沒有測到。

計費方面，`cf-ai-neurons` header 與音訊秒數乘官方費率逐筆精確吻合（9.77 秒 7.59、18.86 秒 14.66、14.06 秒 10.93、11.42 秒 8.88），沒有固定開銷；舊模型 9.60 對公式 9.64 有小幅差距。官方價格：每日免費 10,000 Neurons、00:00 UTC 重置，超額 US$0.011/1,000 Neurons；whisper-large-v3-turbo 與 whisper 定價頁同為 US$0.0005/音訊分鐘（46.63 與 41.14 Neurons）。換算免費額度約 turbo 214 分鐘/日、舊模型 243 分鐘/日，超額後 turbo 約 US$0.031/小時。延遲在 1.2 到 4.3 秒之間（音訊 9.8 到 18.9 秒），segments 只回一段、VTT 有 661 字元，字幕時間軸可用但切分粒度粗，逐字時間戳這次沒有驗證到。

## 程式碼

環境：.NET SDK 11.0.101，TargetFramework net11.0，專案在 `src/WhisperSttLab`，音檔在 `samples/`。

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

## 實際輸出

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

- Cloudflare Workers AI pricing（查證日期 2026-12-30）: https://developers.cloudflare.com/workers-ai/platform/pricing/
- whisper-large-v3-turbo 模型頁: https://developers.cloudflare.com/workers-ai/models/whisper-large-v3-turbo/

免費額度換算成每天三個半小時，個人筆記、會議錄音這類量級其實用不完，真正的成本在後處理：簡繁轉換、專有名詞校正（C# 這種符號型詞彙尤其容易被聽成中文詞），以及長音檔切塊的接縫處理，這次都還沒有量測，留待之後有真人錄音素材再補。
