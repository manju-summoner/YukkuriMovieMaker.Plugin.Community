using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Settings;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS;

/// <summary>
/// Irodori-TTSサーバー（gradio_app.py / gradio_app_voicedesign.py）の合成API（_run_generation・generate）の世代。
/// サーバー側スクリプトの版によって引数の数・並び・参照音声の形が異なるため、呼び出し前に判別して送り分ける。
/// </summary>
internal enum IrodoriTTSApiFormat
{
    /// <summary>v2タグ（enable_watermark あり。TTS 24引数・VoiceDesign 23引数）</summary>
    V2,
    /// <summary>v3タグ（30引数。参照音声は単一の gr.Audio）</summary>
    V3,
    /// <summary>v4系（30引数。2026-11-08 以降の main の通常TTSは末尾に length_check_enabled が増えて31引数。参照音声が gr.File(file_count="multiple") になり配列で送る）</summary>
    V4,
    /// <summary>
    /// v5（2026-12-08 以降の main）。API 名は generate で、VoiceDesign 専用のアプリは無く gradio_app.py の Voice caption で作る。
    /// 入力を set で渡すため /info の引数名が data・progress・param_N になり、入力は UI のラベルで識別する
    /// </summary>
    V5,
}

/// <summary>
/// /gradio_api/info から判別したサーバーのAPI世代と、サーバーが宣言している既定値
/// （チェックポイント・デバイス）。デバイスはサーバーの実行環境依存
/// （CPU版torchでは選択肢が cpu のみになり、cuda を送ると弾かれる）のため、サーバー既定を優先する。
/// 精度は既定が環境依存（choices の先頭）で、採用すると既存ユーザーの合成結果が変わりうるため fp32 固定を維持する。
/// NumStepsAcceptsBlank は num_steps が gr.Textbox（空欄＝モデルに応じた既定ステップ数）のサーバーで true。
/// gr.Slider のサーバーに空文字を送ると int() で弾かれるため、送り分けに使う。
/// Parameters は /info の _run_generation の引数（並び順どおり）。引数名が信頼できるときだけ入り、
/// v3以降と判定できたときは、この並びで配列を作って YMM4 が指定する値を名前で入れる
/// （/info に載る引数が増減・前後しても位置がずれない。hidden の gr.State は /info に載らないので対象外）。
/// HasLengthCheck は Parameters が無いとき（引数名が自動命名・/info を取得できない）に、
/// 通常TTSの固定の配列の末尾に length_check_enabled を足して送るなら true。
/// Gradio は足りない引数を既定値で補わずにエラーにし、余った引数は無視する（Blocks.validate_inputs）ため、
/// 引数の個数で無いと分かるとき以外は足す。
/// v5 の Parameters の Name は、引数名ではなく UI のラベル。
/// </summary>
internal readonly record struct IrodoriTTSApiInfo(
    IrodoriTTSApiFormat Format,
    string? DefaultCheckpoint = null,
    string? ModelDevice = null,
    string? CodecDevice = null,
    bool NumStepsAcceptsBlank = false,
    bool HasLengthCheck = false,
    IReadOnlyList<IrodoriTTSApiParameter>? Parameters = null);

/// <summary>/gradio_api/info の合成APIの引数1つ。Default は Web UI の初期値（parameter_default）</summary>
internal readonly record struct IrodoriTTSApiParameter(string Name, JToken? Default);

/// <summary>
/// v5 以降だけが受け付ける話し方の指定（Style caption と、タグ・Style caption のガイダンス）。
/// v4 以前のサーバーには送らない
/// </summary>
internal readonly record struct IrodoriTTSStyleControls(string StyleCaption, double CfgScaleTag, double CfgScaleStyle)
{
    /// <summary>v5 の gradio_app.py のタグのガイダンスの既定値</summary>
    public const double DefaultCfgScaleTag = 5d;

    /// <summary>v5 の gradio_app.py の Style caption のガイダンスの既定値</summary>
    public const double DefaultCfgScaleStyle = 5d;

    public static IrodoriTTSStyleControls Default => new(string.Empty, DefaultCfgScaleTag, DefaultCfgScaleStyle);
}

internal static class IrodoriTTSAPI
{
    const string V2TTSCheckpoint = "Aratako/Irodori-TTS-500M-v2";
    const string V2VoiceDesignCheckpoint = "Aratako/Irodori-TTS-500M-v2-VoiceDesign";
    const string V3TTSCheckpoint = "Aratako/Irodori-TTS-500M-v3";
    const string V3VoiceDesignCheckpoint = "Aratako/Irodori-TTS-600M-v3-VoiceDesign";
    const string V4Checkpoint = "Aratako/Irodori-TTS-v4.1-Small";
    const string V5Checkpoint = "Aratako/Irodori-TTS-v5-Small";
    const string DefaultDevice = "cuda";
    const string DefaultPrecision = "fp32";

    /// <summary>ステップ数の「自動」を表す値。サーバーにモデルに応じた既定ステップ数を選ばせる</summary>
    internal const int AutoNumSteps = 0;

    /// <summary>
    /// 空欄を受け付けないサーバー（num_steps が gr.Slider の世代）で「自動」のときに送るステップ数。
    /// それらの世代のスライダー既定値と同じで、RF サンプラーの既定に一致する
    /// </summary>
    internal const int LegacyDefaultNumSteps = 40;

    static readonly TimeSpan detectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 合成要求POSTおよび参照音声アップロードの上限。共有HttpClientの既定Timeoutと同じ100秒を既定値とする。
    /// テスト用に差し替え可能。
    /// </summary>
    internal static TimeSpan SynthesisSubmitTimeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>
    /// SSEストリームの無進捗（行を受信しない状態）がこの時間続いたら打ち切る。
    /// 初回のモデルダウンロード（数GB）中はサーバーが長時間無言になりうるため、既定値は30分とする。
    /// SSE全体の絶対上限は<see cref="SynthesisTotalTimeout"/>で独立に適用される。
    /// テスト用に差し替え可能。有効範囲は正の値または<see cref="Timeout.InfiniteTimeSpan"/>で、
    /// <see cref="CancellationTokenSource"/>の制約に従う。
    /// </summary>
    internal static TimeSpan SynthesisResponseTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// SSE全体の絶対上限。<see cref="SynthesisResponseTimeout"/>の無進捗タイムアウトと独立に適用する。
    /// テスト用に差し替え可能。有効範囲は正の値または<see cref="Timeout.InfiniteTimeSpan"/>で、
    /// <see cref="CancellationTokenSource"/>の制約に従う。
    /// </summary>
    internal static TimeSpan SynthesisTotalTimeout { get; set; } = TimeSpan.FromHours(2);

    /// <summary>
    /// 生成音声ダウンロードの上限。長い音声や低速回線を考慮し、共有HttpClientの100秒より長い値とする。
    /// テスト用に差し替え可能。
    /// </summary>
    internal static TimeSpan AudioDownloadTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 合成要求用のHTTPハンドラーを差し替えるテスト用フック。nullの場合は
    /// <see cref="YMMSettings.Default"/>のプロキシ設定からハンドラーを構築する。
    /// 呼び出しごとに新しいインスタンスを返すこと。破棄は呼び出し側のHttpClientが行う。
    /// </summary>
    internal static Func<HttpMessageHandler>? SynthesisHandlerFactory { get; set; }

    internal static HttpClient CreateSynthesisClient()
    {
        var handler = SynthesisHandlerFactory?.Invoke();
        if (handler is null)
        {
            var proxySettings = YMMSettings.Default.Proxy;
            var credentials = proxySettings.HasCredentials
                ? new NetworkCredential(proxySettings.UserName, proxySettings.Password)
                : null;
            var proxy = proxySettings.Mode is ProxyMode.Enable && !string.IsNullOrEmpty(proxySettings.Url)
                ? new WebProxy(proxySettings.Url, true, null, credentials)
                : null;
            handler = new HttpClientHandler
            {
                UseProxy = proxySettings.Mode is not ProxyMode.Disable,
                Proxy = proxy,
                Credentials = credentials,
                DefaultProxyCredentials = credentials,
                UseDefaultCredentials = credentials is null,
            };
        }

        // 合成フロー（info判別・参照音声アップロード・合成要求POST・SSE読取・結果ダウンロード）を
        // 同一クライアントで送り、Cookie（スティッキーセッション等）を共有する。
        // HttpClient.TimeoutはResponseHeadersReadでもストリーム読取に効くため無制限にし、各工程を個別のCTSで制御する。
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpClientFactory.UserAgent);
        return client;
    }

    // baseUrl（末尾スラッシュ除去済み）→ 最後に判別できたAPI情報。
    // 一過性のinfo取得失敗で既存ユーザーの合成を壊さないためのフォールバック用
    static readonly ConcurrentDictionary<string, IrodoriTTSApiInfo> infoCache = new();

    /// <summary>
    /// 最後に音声合成できたサーバーの世代（YMM4 を起動してから一度も合成していなければ null）。
    /// サーバーに問い合わせずに、発音のパレットで最初に出すタブを決めるのに使う
    /// </summary>
    internal static IrodoriTTSApiFormat? LastDetectedFormat { get; set; }

    public static async Task<bool> HealthCheckAsync(string baseUrl)
    {
        try
        {
            var client = HttpClientFactory.Client;
            using var response = await client.GetAsync($"{baseUrl.TrimEnd('/')}/gradio_api/openapi.json");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Log.Default.Write("Irodori-TTS HealthCheck failed", ex);
            return false;
        }
    }

    /// <summary>
    /// /gradio_api/info から合成APIの引数構成を取得してAPI世代と既定チェックポイントを判別する。
    /// 一時的な失敗で誤った世代を確定させないよう数回リトライし、それでも失敗した場合は
    /// 同じサーバーで前回判別できた情報→それも無ければ現行上流（v4）形式の順でフォールバックする
    /// （infoと合成APIは同一サーバーのため、infoが継続的に取れない状況では合成自体も失敗する見込み）。
    /// ただし前回判別できた世代が v5 のときは、/info 無しでは入力を識別できないため例外にする。
    /// </summary>
    internal static async Task<IrodoriTTSApiInfo> DetectApiInfoAsync(HttpClient client, string baseUrl)
    {
        const int maxAttempts = 3;
        var key = baseUrl.TrimEnd('/');
        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            string json;
            try
            {
                using var cts = new CancellationTokenSource(detectTimeout);
                json = await client.GetStringAsync($"{key}/gradio_api/info", cts.Token);
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < maxAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(500));
                continue;
            }

            try
            {
                var info = ParseApiInfo(json);
                infoCache[key] = info;
                return info;
            }
            catch (Exception ex)
            {
                // 応答の解析失敗はリトライしても結果が変わらないため即フォールバックへ
                lastError = ex;
                break;
            }
        }

        if (infoCache.TryGetValue(key, out var cached))
        {
            // v5 は入力をラベルでしか識別できず、/info 無しでは送る配列を組み立てられない
            if (cached.Format is IrodoriTTSApiFormat.V5)
                throw new InvalidOperationException("Failed to get the Irodori-TTS server's API info.", lastError);
            Log.Default.Write($"Irodori-TTS API format detection failed. Using last known format ({cached.Format}).", lastError!);
            // 同一URLでTTS/VoiceDesignアプリを切り替える構成（YMM4管理モード）では、
            // キャッシュ済みの既定チェックポイントが別アプリのものである可能性があるため世代とデバイス系のみ引き継ぐ。
            // num_steps の空欄可否も引き継がない（サーバーを別版に差し替えた直後に空文字を Slider へ送らないため。整数はどの版でも通る）
            // 引数の並びも別アプリのものである可能性があるため引き継がず、固定の配列で送る。
            // その配列には length_check_enabled を足す（Gradio は余った引数を無視するので、length_check_enabled の無い版にも通る）
            return cached with { DefaultCheckpoint = null, NumStepsAcceptsBlank = false, HasLengthCheck = true, Parameters = null };
        }
        Log.Default.Write("Irodori-TTS API format detection failed. Fallback to v4 format.", lastError!);
        return new(IrodoriTTSApiFormat.V4, HasLengthCheck: true);
    }

    internal static IrodoriTTSApiInfo ParseApiInfo(string infoJson)
    {
        var info = JObject.Parse(infoJson);
        if (info["named_endpoints"] is not JObject namedEndpoints)
            throw new InvalidOperationException("named_endpoints not found in Gradio API info.");
        if (namedEndpoints["/_run_generation"] is JObject endpoint)
            return ParseRunGenerationParameters(GetParameterObjects(endpoint, "_run_generation"));
        if (namedEndpoints["/generate"] is JObject v5Endpoint)
            return ParseV5Parameters(GetParameterObjects(v5Endpoint, "generate"));
        throw new InvalidOperationException("Neither _run_generation nor generate endpoint was found in Gradio API info.");
    }

    static JObject[] GetParameterObjects(JObject endpoint, string apiName)
    {
        if (endpoint["parameters"] is not JArray parameters)
            throw new InvalidOperationException($"{apiName} parameters are missing or not an array in Gradio API info.");

        var paramObjects = parameters.OfType<JObject>().ToArray();
        if (paramObjects.Length == 0)
            throw new InvalidOperationException($"{apiName} has no parameters in Gradio API info.");
        return paramObjects;
    }

    /// <summary>
    /// v5 の generate の入力を、UI のラベルと既定値で持つ。
    /// 引数名（data・progress・param_N）は入力と対応しないので使わない
    /// </summary>
    static IrodoriTTSApiInfo ParseV5Parameters(JObject[] paramObjects)
    {
        var parameters = paramObjects
            .Select(p => new IrodoriTTSApiParameter(p["label"]?.ToString() ?? string.Empty, p["parameter_default"]?.DeepClone()))
            .ToArray();
        var checkpoint = parameters.FirstOrDefault(p => p.Name == V5Labels.Checkpoint).Default;
        var defaultCheckpoint = checkpoint?.Type == JTokenType.String ? checkpoint.ToString() : null;
        return new(
            IrodoriTTSApiFormat.V5,
            DefaultCheckpoint: string.IsNullOrWhiteSpace(defaultCheckpoint) ? null : defaultCheckpoint,
            NumStepsAcceptsBlank: true,
            Parameters: parameters);
    }

    static IrodoriTTSApiInfo ParseRunGenerationParameters(JObject[] paramObjects)
    {
        // Gradioはシグネチャを取れないと param_0, param_1, ... を自動命名するため、
        // 実名（自動命名でない名前）が取れたかどうかで判別方法を切り替える。
        // 全世代共通で存在する checkpoint が実名に含まれない場合は名前が信頼できないとみなす
        var names = paramObjects
            .Select(p => p["parameter_name"]?.ToString() ?? string.Empty)
            .Where(n => n.Length > 0 && !IsAutoGeneratedParameterName(n))
            .ToArray();

        var usePosition = !names.Contains("checkpoint");
        var format = usePosition
            ? DetectFormatFromParameterShape(paramObjects)
            : DetectFormatFromParameterNames(names, paramObjects);

        // num_steps は世代ではなくスクリプトの版で Slider → Textbox に変わったため、コンポーネント型で個別に見る。
        // 名前が信頼できないときは位置で当てるより整数を送るほうが安全（どの世代でも整数は通る）
        var numStepsAcceptsBlank = !usePosition && paramObjects.Any(p =>
            p["parameter_name"]?.ToString() == "num_steps" && HasComponent(p, "Textbox"));

        // 名前が信頼できるときは、引数の並びと既定値を持っておき、送る配列を名前で組み立てる。
        // Gradio が param_N にするのは関数の名前付き引数より後ろ（*args）と予約名の入力だけなので、混ざっていても名前で組み立てる。
        // 既定値は複製して /info の応答全体への参照を切る（infoCache に残るため）
        var namedParameters = usePosition
            ? null
            : paramObjects
                .Select(p => new IrodoriTTSApiParameter(p["parameter_name"]?.ToString() ?? string.Empty, p["parameter_default"]?.DeepClone()))
                .ToArray();

        // 名前が信頼できないときは個数で決める（v3以降の通常TTSは30個、length_check_enabled のある版は31個）
        var hasLengthCheck = usePosition && paramObjects.Length > 30;

        // 空欄時に使う、サーバーが宣言している既定値
        // （gr.Textbox / gr.Dropdown の value= が /info の parameter_default にそのまま載る。
        //   チェックポイントはローカル運用も含めWeb UIの既定と一致し、
        //   デバイス・精度はサーバーの実行環境（CUDAの有無等）に合った値になる）
        // 引数の並びは全世代共通で checkpoint, model_device, model_precision, codec_device, codec_precision
        // のため、自動命名で名前が信頼できないときに限り位置から拾う
        return new(
            format,
            DefaultCheckpoint: GetServerDefault(paramObjects, "checkpoint", 0, usePosition),
            ModelDevice: GetServerDefault(paramObjects, "model_device", 1, usePosition),
            CodecDevice: GetServerDefault(paramObjects, "codec_device", 3, usePosition),
            NumStepsAcceptsBlank: numStepsAcceptsBlank,
            HasLengthCheck: hasLengthCheck,
            Parameters: namedParameters);
    }

    /// <summary>
    /// 固定の並び（names）で組み立てた値（values）を、サーバーの引数の並びに入れ直す。
    /// YMM4 が値を持たない引数には /info の既定値（無ければ null）を、サーバーに無い引数は送らない。
    /// requiredNames の引数がサーバーに無いときは、既定値（空の本文・参照音声なし等）で黙って合成させずに例外にする。
    /// </summary>
    static JArray ArrangeByName(
        IReadOnlyList<IrodoriTTSApiParameter> parameters,
        string[] names,
        JArray values,
        params string[] requiredNames) =>
        ArrangeByName(
            parameters, names, values,
            "_run_generation has no '{0}' parameter. " +
            "The URL may point to the other app (gradio_app.py for TTS, gradio_app_voicedesign.py for VoiceDesign), " +
            "or this version of Irodori-TTS is not supported.",
            requiredNames);

    static JArray ArrangeByName(
        IReadOnlyList<IrodoriTTSApiParameter> parameters,
        string[] names,
        JArray values,
        string missingMessageFormat,
        string[] requiredNames)
    {
        foreach (var required in requiredNames)
        {
            if (!parameters.Any(p => p.Name == required))
                throw new InvalidOperationException(
                    "The Irodori-TTS server's " + string.Format(CultureInfo.InvariantCulture, missingMessageFormat, required));
        }

        var valueByName = new Dictionary<string, JToken>(names.Length);
        for (var i = 0; i < names.Length; i++)
            valueByName[names[i]] = values[i];

        var arranged = new JArray();
        foreach (var parameter in parameters)
        {
            arranged.Add(valueByName.TryGetValue(parameter.Name, out var value)
                ? value.DeepClone()
                : parameter.Default?.DeepClone() ?? JValue.CreateNull());
        }
        return arranged;
    }

    /// <summary>
    /// num_steps に送る値を決める。「自動」は空欄を受け付けるサーバーにだけ空文字で送り、
    /// それ以外のサーバーには従来のスライダー既定値を整数で送る。
    /// </summary>
    internal static JToken ResolveNumSteps(IrodoriTTSApiInfo info, int numSteps)
    {
        if (numSteps != AutoNumSteps)
            return numSteps;
        return info.NumStepsAcceptsBlank ? string.Empty : LegacyDefaultNumSteps;
    }

    static string? GetServerDefault(JObject[] paramObjects, string parameterName, int position, bool usePosition)
    {
        var parameter = paramObjects.FirstOrDefault(p => p["parameter_name"]?.ToString() == parameterName);
        if (parameter is null && usePosition && position < paramObjects.Length)
            parameter = paramObjects[position];
        var token = parameter?["parameter_default"];
        var value = token?.Type == JTokenType.String ? token.ToString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    static bool IsAutoGeneratedParameterName(string name) =>
        name.Length > "param_".Length
        && name.StartsWith("param_", StringComparison.Ordinal)
        && name["param_".Length..].All(char.IsAsciiDigit);

    static IrodoriTTSApiFormat DetectFormatFromParameterNames(string[] names, JObject[] paramObjects)
    {
        // seconds_raw はv3タグで追加された引数。無ければv2世代
        if (!names.Contains("seconds_raw"))
            return IrodoriTTSApiFormat.V2;

        // VoiceDesignサーバーは参照音声の引数名で判別できる（v3: ref_wav → v4: ref_wavs に改名）
        if (names.Contains("ref_wavs"))
            return IrodoriTTSApiFormat.V4;
        if (names.Contains("ref_wav"))
            return IrodoriTTSApiFormat.V3;

        // 通常TTSサーバーは引数名が同一なので、uploaded_audio のコンポーネント型で判別する
        // （v3: gr.Audio＝単一ファイル → v4: gr.File(file_count="multiple")＝配列）
        var uploadedAudio = paramObjects.FirstOrDefault(p => p["parameter_name"]?.ToString() == "uploaded_audio");
        if (HasComponent(uploadedAudio, "Audio"))
            return IrodoriTTSApiFormat.V3;
        return IrodoriTTSApiFormat.V4;
    }

    static IrodoriTTSApiFormat DetectFormatFromParameterShape(JObject[] paramObjects)
    {
        // 引数の実名が取れないサーバー向けのフォールバック判別。
        // 引数の個数はv2世代（hidden Stateを除き22〜23個）とv3以降（30個以上）で明確に分かれる
        if (paramObjects.Length < 30)
            return IrodoriTTSApiFormat.V2;

        // v3世代は参照音声にAudioコンポーネントを使う（v4はFileに変更された）
        return paramObjects.Any(p => HasComponent(p, "Audio"))
            ? IrodoriTTSApiFormat.V3
            : IrodoriTTSApiFormat.V4;
    }

    static bool HasComponent(JObject? parameter, string component) =>
        string.Equals(parameter?["component"]?.ToString(), component, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// チェックポイント欄が空のときに使うチェックポイントを解決する。
    /// ユーザー指定 → サーバーが宣言している既定 → 世代別の上流フォールバック値
    /// （ローカルチェックポイントが無いときに各世代の gradio スクリプトが使う値）の優先順。
    /// </summary>
    internal static string ResolveCheckpoint(string checkpoint, IrodoriTTSApiInfo info, bool isVoiceDesign)
    {
        if (!string.IsNullOrWhiteSpace(checkpoint))
            return checkpoint;
        if (!string.IsNullOrWhiteSpace(info.DefaultCheckpoint))
            return info.DefaultCheckpoint;
        return info.Format switch
        {
            IrodoriTTSApiFormat.V2 => isVoiceDesign ? V2VoiceDesignCheckpoint : V2TTSCheckpoint,
            IrodoriTTSApiFormat.V3 => isVoiceDesign ? V3VoiceDesignCheckpoint : V3TTSCheckpoint,
            IrodoriTTSApiFormat.V5 => V5Checkpoint,
            _ => V4Checkpoint,
        };
    }

    static string GetApiName(IrodoriTTSApiFormat format) =>
        format is IrodoriTTSApiFormat.V5 ? "generate" : "_run_generation";

    /// <summary>v5 の gradio_app.py の generate の入力のラベル（UI の表示名）</summary>
    static class V5Labels
    {
        public const string Checkpoint = "Checkpoint";
        public const string ModelPrecision = "Model precision";
        public const string CodecPrecision = "Codec precision";
        public const string Text = "Text";
        public const string Speaker = "Speaker";
        public const string VoiceCaption = "Voice caption";
        public const string ReferenceAudio = "Reference audio (one or several clips, concatenated in this order)";
        public const string StyleCaption = "Style caption (optional)";
        public const string Candidates = "Candidates";
        public const string Seed = "Seed";
        public const string SamplingSteps = "Sampling steps";
        public const string TextGuidance = "Text guidance";
        public const string TagGuidance = "Tag guidance";
        public const string SpeakerGuidance = "Speaker guidance";
        public const string StyleGuidance = "Style caption guidance";
    }

    /// <summary>v5 の Speaker（gr.Radio）の値</summary>
    const string V5SpeakerReference = "reference";
    const string V5SpeakerVoiceCaption = "voice_caption";

    /// <summary>
    /// v5 の generate に送る配列を、ラベルで組み立てる。
    /// YMM4 が値を持たない入力はサーバーの既定値（Web UI の初期値）のまま送る
    /// </summary>
    static JArray CreateV5Data(IrodoriTTSApiInfo info, (string Label, JToken Value)[] values, params string[] requiredLabels)
    {
        if (info.Parameters is null)
            throw new InvalidOperationException("The Irodori-TTS v5 server's inputs are unknown.");
        return ArrangeByName(
            info.Parameters,
            values.Select(v => v.Label).ToArray(),
            new JArray(values.Select(v => v.Value)),
            "generate has no '{0}' input. This version of Irodori-TTS is not supported.",
            requiredLabels);
    }

    /// <summary>v5 のステップ数は gr.Textbox（空欄＝モデルに応じた既定）なので文字列で送る</summary>
    static string ResolveV5NumSteps(int numSteps) =>
        numSteps == AutoNumSteps ? string.Empty : numSteps.ToString(CultureInfo.InvariantCulture);

    public static async Task SynthesizeAsync(
        string baseUrl,
        string text,
        string refFilePath,
        int numSteps,
        double cfgScaleText,
        double cfgScaleSpeaker,
        string outputPath,
        string checkpoint = "",
        IrodoriTTSStyleControls? styleControls = null)
    {
        using var client = CreateSynthesisClient();
        var info = await DetectApiInfoAsync(client, baseUrl);

        // ref-wav を Gradio にアップロード（セキュリティ制約回避）
        var uploadedPath = await UploadFileAsync(client, baseUrl, refFilePath);
        var uploadedAudio = new JObject { ["path"] = uploadedPath, ["meta"] = new JObject { ["_type"] = "gradio.FileData" } };

        var ttsCheckpoint = ResolveCheckpoint(checkpoint, info, isVoiceDesign: false);
        var data = CreateSynthesizeData(info, ttsCheckpoint, text, uploadedAudio, numSteps, cfgScaleText, cfgScaleSpeaker, styleControls);

        var result = await CallGradioAsync(client, baseUrl, GetApiName(info.Format), data);
        await DownloadFirstAudioResult(client, result, outputPath);
        // 参照音声の作成（VoiceDesign）は別の版のサーバーを使うことがあるので、記録するのは音声合成のサーバーだけにする。
        // /info を取れずに世代を推測したときも、合成できたなら v5（generate）かそれより前かは合っているので、合成できたときだけ記録する
        LastDetectedFormat = info.Format;
    }

    internal static JArray CreateSynthesizeData(
        IrodoriTTSApiInfo info,
        string checkpoint,
        string text,
        JToken uploadedAudio,
        int numSteps,
        double cfgScaleText,
        double cfgScaleSpeaker,
        IrodoriTTSStyleControls? styleControls = null)
    {
        if (info.Format is IrodoriTTSApiFormat.V5)
        {
            var style = styleControls ?? IrodoriTTSStyleControls.Default;
            // 精度は v4 以前と同じく fp32 に固定する。デバイスはサーバーの既定（実行環境に合った値）のまま送る
            List<(string Label, JToken Value)> values =
            [
                (V5Labels.Checkpoint, checkpoint),
                (V5Labels.ModelPrecision, DefaultPrecision),
                (V5Labels.CodecPrecision, DefaultPrecision),
                (V5Labels.Text, text),
                (V5Labels.Speaker, V5SpeakerReference),
                (V5Labels.ReferenceAudio, new JArray(uploadedAudio)),
                (V5Labels.Candidates, 1),
                (V5Labels.Seed, string.Empty),
                (V5Labels.SamplingSteps, ResolveV5NumSteps(numSteps)),
                (V5Labels.TextGuidance, cfgScaleText),
                (V5Labels.TagGuidance, style.CfgScaleTag),
                (V5Labels.SpeakerGuidance, cfgScaleSpeaker),
                (V5Labels.StyleGuidance, style.CfgScaleStyle),
            ];
            List<string> requiredLabels = [V5Labels.Checkpoint, V5Labels.Text, V5Labels.Speaker, V5Labels.ReferenceAudio];
            // 空欄のときはサーバーの既定（Style caption なし）のまま送る。
            // 書いてあるのに入力が見つからないときは、ユーザーの指定を黙って捨てずにエラーにする
            if (!string.IsNullOrWhiteSpace(style.StyleCaption))
            {
                values.Add((V5Labels.StyleCaption, style.StyleCaption));
                requiredLabels.Add(V5Labels.StyleCaption);
            }
            return CreateV5Data(info, [.. values], [.. requiredLabels]);
        }

        // デバイスはサーバーが宣言する既定を優先する（CPU版torchのサーバーに cuda を送ると弾かれる）
        var modelDevice = info.ModelDevice ?? DefaultDevice;
        var codecDevice = info.CodecDevice ?? DefaultDevice;

        if (info.Format is IrodoriTTSApiFormat.V2)
        {
            // v2タグの gradio_app.py の _run_generation に対応
            // 24 params: checkpoint, model_device, model_precision, codec_device, codec_precision,
            //   enable_watermark (hidden State), text, uploaded_audio, num_steps, num_candidates,
            //   seed_raw, cfg_guidance_mode, cfg_scale_text, cfg_scale_speaker, cfg_scale_raw,
            //   cfg_min_t, cfg_max_t, context_kv_cache, truncation_factor_raw,
            //   rescale_k_raw, rescale_sigma_raw, speaker_kv_scale_raw,
            //   speaker_kv_min_t_raw, speaker_kv_max_layers_raw
            return
            [
                checkpoint,                // checkpoint
                modelDevice,               // model_device
                DefaultPrecision,          // model_precision
                codecDevice,               // codec_device
                DefaultPrecision,          // codec_precision
                false,                     // enable_watermark (hidden State component)
                text,                      // text
                uploadedAudio,             // uploaded_audio (ref-wav)
                ResolveNumSteps(info, numSteps), // num_steps
                1,                         // num_candidates
                "",                        // seed_raw (empty = random)
                "independent",             // cfg_guidance_mode
                cfgScaleText,              // cfg_scale_text
                cfgScaleSpeaker,           // cfg_scale_speaker
                "",                        // cfg_scale_raw
                0.5,                       // cfg_min_t
                1.0,                       // cfg_max_t
                true,                      // context_kv_cache
                "",                        // truncation_factor_raw
                "",                        // rescale_k_raw
                "",                        // rescale_sigma_raw
                "",                        // speaker_kv_scale_raw
                "",                        // speaker_kv_min_t_raw
                "",                        // speaker_kv_max_layers_raw
            ];
        }

        // v3タグ以降の gradio_app.py の _run_generation に対応（並びは SynthesizeParameterNames）。
        // 2026-11-08 以降の main は末尾に length_check_enabled が増えて31個
        // v4は uploaded_audio が gr.File(file_count="multiple") のため FileData の配列で送る
        var refAudio = info.Format is IrodoriTTSApiFormat.V4
            ? new JArray(uploadedAudio)
            : uploadedAudio;
        JArray data =
        [
            checkpoint,                // checkpoint
            modelDevice,               // model_device
            DefaultPrecision,          // model_precision
            codecDevice,               // codec_device
            DefaultPrecision,          // codec_precision
            text,                      // text
            refAudio,                  // uploaded_audio (ref-wav)
            JValue.CreateNull(),       // uploaded_speaker_embedding
            "",                        // speaker_embedding_path_raw
            ResolveNumSteps(info, numSteps), // num_steps
            1,                         // num_candidates
            "",                        // seed_raw (empty = random)
            "",                        // seconds_raw（空欄 = 自動）
            1.0,                       // duration_scale
            "linear",                  // t_schedule_mode
            -1.0,                      // sway_coeff
            "independent",             // cfg_guidance_mode
            cfgScaleText,              // cfg_scale_text
            cfgScaleSpeaker,           // cfg_scale_speaker
            "",                        // cfg_scale_raw
            0.5,                       // cfg_min_t
            1.0,                       // cfg_max_t
            true,                      // context_kv_cache
            "",                        // truncation_factor_raw
            "",                        // rescale_k_raw
            "",                        // rescale_sigma_raw
            "",                        // speaker_kv_scale_raw
            "",                        // speaker_kv_min_t_raw（空欄 = サーバー側既定。v2形式と挙動を揃える）
            "",                        // speaker_kv_max_layers_raw
            "",                        // lora_adapter_raw
        ];
        // length_check_enabled（二度合成しない）は、サーバーの既定値に依らず false で送る。
        // 名前で組み立てるときは、この引数の無いサーバーには送られない
        if (info.Parameters is not null)
        {
            data.Add(false);
            return ArrangeByName(info.Parameters, SynthesizeParameterNames, data, "text", "uploaded_audio");
        }
        if (info.HasLengthCheck)
            data.Add(false);
        return data;
    }

    /// <summary>
    /// v3タグ以降の gradio_app.py の _run_generation の引数名（CreateSynthesizeData の固定の配列の並び）。
    /// 末尾の length_check_enabled は 2026-11-08 以降の main だけにある
    /// </summary>
    static readonly string[] SynthesizeParameterNames =
    [
        "checkpoint", "model_device", "model_precision", "codec_device", "codec_precision",
        "text", "uploaded_audio", "uploaded_speaker_embedding", "speaker_embedding_path_raw",
        "num_steps", "num_candidates", "seed_raw", "seconds_raw", "duration_scale", "t_schedule_mode",
        "sway_coeff", "cfg_guidance_mode", "cfg_scale_text", "cfg_scale_speaker", "cfg_scale_raw",
        "cfg_min_t", "cfg_max_t", "context_kv_cache", "truncation_factor_raw", "rescale_k_raw",
        "rescale_sigma_raw", "speaker_kv_scale_raw", "speaker_kv_min_t_raw",
        "speaker_kv_max_layers_raw", "lora_adapter_raw", "length_check_enabled",
    ];

    /// <summary>
    /// v3タグ以降の gradio_app_voicedesign.py の _run_generation の引数名（CreateVoiceDesignData の固定の配列の並び）。
    /// 参照音声の引数は v3 が ref_wav、v4 が ref_wavs
    /// </summary>
    static string[] GetVoiceDesignParameterNames(IrodoriTTSApiFormat format) =>
    [
        "checkpoint", "model_device", "model_precision", "codec_device", "codec_precision",
        "text", "caption", format is IrodoriTTSApiFormat.V4 ? "ref_wavs" : "ref_wav",
        "num_steps", "num_candidates", "seed_raw",
        "seconds_raw", "duration_scale", "t_schedule_mode", "sway_coeff",
        "cfg_guidance_mode", "cfg_scale_text", "cfg_scale_caption", "cfg_scale_speaker",
        "cfg_scale_raw", "cfg_min_t", "cfg_max_t", "context_kv_cache",
        "speaker_kv_scale_raw", "max_text_len_raw", "max_caption_len_raw",
        "truncation_factor_raw", "rescale_k_raw", "rescale_sigma_raw", "lora_adapter_raw",
    ];

    public static async Task VoiceDesignAsync(
        string baseUrl,
        string text,
        string caption,
        string seed,
        int numSteps,
        string outputPath,
        string checkpoint = "")
    {
        using var client = CreateSynthesisClient();
        var info = await DetectApiInfoAsync(client, baseUrl);

        var vdCheckpoint = ResolveCheckpoint(checkpoint, info, isVoiceDesign: true);
        var data = CreateVoiceDesignData(info, vdCheckpoint, text, caption, seed, numSteps);

        var result = await CallGradioAsync(client, baseUrl, GetApiName(info.Format), data);
        await DownloadFirstAudioResult(client, result, outputPath);
    }

    internal static JArray CreateVoiceDesignData(
        IrodoriTTSApiInfo info,
        string checkpoint,
        string text,
        string caption,
        string seed,
        int numSteps)
    {
        if (info.Format is IrodoriTTSApiFormat.V5)
        {
            // v5 にキャプション専用の CFG は無く、Voice caption のガイダンスはサーバーの既定のまま送る
            return CreateV5Data(
                info,
                [
                    (V5Labels.Checkpoint, checkpoint),
                    (V5Labels.ModelPrecision, DefaultPrecision),
                    (V5Labels.CodecPrecision, DefaultPrecision),
                    (V5Labels.Text, text),
                    (V5Labels.Speaker, V5SpeakerVoiceCaption),
                    (V5Labels.VoiceCaption, caption),
                    (V5Labels.Candidates, 1),
                    (V5Labels.Seed, seed),
                    (V5Labels.SamplingSteps, ResolveV5NumSteps(numSteps)),
                ],
                V5Labels.Checkpoint, V5Labels.Text, V5Labels.Speaker, V5Labels.VoiceCaption);
        }

        // デバイスはサーバーが宣言する既定を優先する（CPU版torchのサーバーに cuda を送ると弾かれる）
        var modelDevice = info.ModelDevice ?? DefaultDevice;
        var codecDevice = info.CodecDevice ?? DefaultDevice;

        if (info.Format is IrodoriTTSApiFormat.V2)
        {
            // v2タグの gradio_app_voicedesign.py の _run_generation に対応
            // 23 params: checkpoint, model_device, model_precision, codec_device, codec_precision,
            //   enable_watermark (hidden State), text, caption, num_steps, num_candidates,
            //   seed_raw, cfg_guidance_mode, cfg_scale_text, cfg_scale_caption, cfg_scale_raw,
            //   cfg_min_t, cfg_max_t, context_kv_cache, max_text_len_raw, max_caption_len_raw,
            //   truncation_factor_raw, rescale_k_raw, rescale_sigma_raw
            return
            [
                checkpoint,                // checkpoint
                modelDevice,               // model_device
                DefaultPrecision,          // model_precision
                codecDevice,               // codec_device
                DefaultPrecision,          // codec_precision
                false,                     // enable_watermark (hidden State component)
                text,                      // text
                caption,                   // caption
                ResolveNumSteps(info, numSteps), // num_steps
                1,                         // num_candidates
                seed,                      // seed_raw
                "independent",             // cfg_guidance_mode
                2.0,                       // cfg_scale_text (VoiceDesign default)
                4.0,                       // cfg_scale_caption (VoiceDesign default)
                "",                        // cfg_scale_raw
                0.5,                       // cfg_min_t
                1.0,                       // cfg_max_t
                true,                      // context_kv_cache
                "",                        // max_text_len_raw
                "",                        // max_caption_len_raw
                "",                        // truncation_factor_raw
                "",                        // rescale_k_raw
                "",                        // rescale_sigma_raw
            ];
        }

        // v3タグ以降の gradio_app_voicedesign.py の _run_generation に対応（並びは GetVoiceDesignParameterNames）
        // 参照音声はVoiceDesignでは使わないため、v3（単一）/v4（複数）とも null でよい
        JArray data =
        [
            checkpoint,                // checkpoint
            modelDevice,               // model_device
            DefaultPrecision,          // model_precision
            codecDevice,               // codec_device
            DefaultPrecision,          // codec_precision
            text,                      // text
            caption,                   // caption
            JValue.CreateNull(),       // ref_wav / ref_wavs（VoiceDesignでは参照音声なし）
            ResolveNumSteps(info, numSteps), // num_steps
            1,                         // num_candidates
            seed,                      // seed_raw
            "",                        // seconds_raw（空欄 = 自動）
            1.0,                       // duration_scale
            "linear",                  // t_schedule_mode
            -1.0,                      // sway_coeff
            "independent",             // cfg_guidance_mode
            3.0,                       // cfg_scale_text
            4.0,                       // cfg_scale_caption
            5.0,                       // cfg_scale_speaker
            "",                        // cfg_scale_raw
            0.5,                       // cfg_min_t
            1.0,                       // cfg_max_t
            true,                      // context_kv_cache
            "",                        // speaker_kv_scale_raw
            "",                        // max_text_len_raw
            "",                        // max_caption_len_raw
            "",                        // truncation_factor_raw
            "",                        // rescale_k_raw
            "",                        // rescale_sigma_raw
            "",                        // lora_adapter_raw
        ];
        return info.Parameters is null
            ? data
            : ArrangeByName(info.Parameters, GetVoiceDesignParameterNames(info.Format), data, "text", "caption");
    }

    internal static async Task<JArray> CallGradioAsync(HttpClient client, string baseUrl, string apiName, JArray data)
    {
        var url = $"{baseUrl.TrimEnd('/')}/gradio_api/call/{apiName}";

        // Step 1: POST to submit
        var payload = new JObject { ["data"] = data };
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");

        string eventId;
        var submitTimeout = SynthesisSubmitTimeout;
        using (var submitCts = new CancellationTokenSource(submitTimeout))
        {
            try
            {
                using var postResponse = await client.SendAsync(request, submitCts.Token);
                postResponse.EnsureSuccessStatusCode();

                var postBody = await postResponse.Content.ReadAsStringAsync(submitCts.Token);
                var postResult = JObject.Parse(postBody);
                eventId = postResult["event_id"]?.ToString()
                    ?? throw new InvalidOperationException("No event_id in Gradio response.");
            }
            catch (OperationCanceledException ex) when (submitCts.IsCancellationRequested)
            {
                throw new TimeoutException($"Irodori-TTS request submission timed out after {submitTimeout}.", ex);
            }
        }

        // Step 2: GET SSE stream for result
        var resultUrl = $"{url}/{eventId}";
        var responseTimeout = SynthesisResponseTimeout;
        var totalTimeout = SynthesisTotalTimeout;
        using var responseCts = new CancellationTokenSource(responseTimeout);
        using var totalCts = new CancellationTokenSource(totalTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(responseCts.Token, totalCts.Token);
        try
        {
            using var getResponse = await client.GetAsync(resultUrl, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            getResponse.EnsureSuccessStatusCode();

            using var stream = await getResponse.Content.ReadAsStreamAsync(linkedCts.Token);
            using var reader = new StreamReader(stream);

            string? currentEvent = null;
            while (await reader.ReadLineAsync(linkedCts.Token) is { } line)
            {
                // 行受信直後から再設定までにタイマーが発火すると延長されない極小の競合窓があるが、
                // タイムアウト境界上の無進捗として許容する。
                responseCts.CancelAfter(responseTimeout);
                if (line.StartsWith("event: "))
                {
                    currentEvent = line["event: ".Length..];
                }
                else if (line.StartsWith("data: ") && currentEvent == "complete")
                {
                    var dataStr = line["data: ".Length..];
                    return JArray.Parse(dataStr);
                }
                else if (currentEvent == "error" && line.StartsWith("data: "))
                {
                    var errorData = line["data: ".Length..];
                    throw new InvalidOperationException($"Gradio error: {errorData}");
                }
            }

            throw new InvalidOperationException("Gradio stream ended without a complete event.");
        }
        catch (OperationCanceledException ex) when (responseCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Irodori-TTS synthesis produced no response for {responseTimeout}.", ex);
        }
        catch (OperationCanceledException ex) when (totalCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Irodori-TTS synthesis did not complete within {totalTimeout}.", ex);
        }
    }

    static async Task<string> UploadFileAsync(HttpClient client, string baseUrl, string filePath)
    {
        var url = $"{baseUrl.TrimEnd('/')}/gradio_api/upload";

        using var content = new MultipartFormDataContent();
        using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var streamContent = new StreamContent(fileStream);
        content.Add(streamContent, "files", Path.GetFileName(filePath));

        var timeout = SynthesisSubmitTimeout;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var response = await client.PostAsync(url, content, cts.Token);
            response.EnsureSuccessStatusCode();

            var responseText = await response.Content.ReadAsStringAsync(cts.Token);
            var paths = JArray.Parse(responseText);
            return paths[0]?.ToString()
                ?? throw new InvalidOperationException("Failed to upload file to Gradio.");
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Irodori-TTS reference audio upload timed out after {timeout}.", ex);
        }
    }

    static async Task DownloadFirstAudioResult(HttpClient client, JArray result, string outputPath)
    {
        // Gradio returns update objects: {"value": {"url": "...", "path": "..."}, "__type__": "update"}
        // Find the first item with a non-null value containing audio file info
        foreach (var item in result)
        {
            // Extract the actual file data (may be nested in "value" or at top level)
            var fileData = item is JObject obj && obj["__type__"]?.ToString() == "update"
                ? obj["value"] as JObject
                : item as JObject;

            if (fileData == null || fileData.Type == JTokenType.Null)
                continue;

            // Try URL download first
            var url = fileData["url"]?.ToString();
            if (!string.IsNullOrEmpty(url))
            {
                var timeout = AudioDownloadTimeout;
                using var cts = new CancellationTokenSource(timeout);
                try
                {
                    using var audioResponse = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    audioResponse.EnsureSuccessStatusCode();

                    var directory = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    await audioResponse.Content.CopyToAsync(fileStream, cts.Token);
                    return;
                }
                catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
                {
                    throw new TimeoutException($"Irodori-TTS audio download timed out after {timeout}.", ex);
                }
            }

            // Fallback to local file path
            var path = fileData["path"]?.ToString();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                var directory = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.Copy(path, outputPath, overwrite: true);
                return;
            }
        }

        throw new InvalidOperationException("No audio file found in Gradio response.");
    }
}
