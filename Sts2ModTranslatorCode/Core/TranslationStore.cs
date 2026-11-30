using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Sts2ModTranslator.Core;

/// <summary>
/// %APPDATA%\Sts2ModTranslator\ 의 파일 입출력 담당.
///
/// 레이아웃(데이터 파일 확장자 = <see cref="DataExt"/>):
///   source/{id}/eng/{table}.txt        — 원문(영어) 참조본. 매번 새로 씀(읽기 전용 취급).
///   overrides/{id}/{lang}/{table}.txt   — 번역 입력칸. 값이 비어 있으면 미번역(원문 fallback).
///                                         기존 파일은 절대 덮어쓰지 않고, 새 키만 추가한다.
///   supported_mods.txt                  — 지원/미지원 모드 목록 + 진행률 리포트.
/// 파일 내용은 모두 JSON 이지만, 확장자를 .json 으로 두면 STS2 ModManager 가 mods\ 트리의
/// 모든 .json 을 매니페스트로 파싱 시도해 부팅 시 "missing id" 로그를 남기므로 .txt 로 저장한다.
/// </summary>
public static class TranslationStore
{
    private static string? _rootCache;

    /// <summary>
    /// 번역 데이터 파일 확장자. 내용은 JSON 이지만 .json 으로 두면 ModManager 가 매니페스트로
    /// 오인해 부팅 로그에 "missing id" 가 쌓이므로 .txt 를 쓴다. (진짜 매니페스트만 .json 유지.)
    /// </summary>
    public const string DataExt = ".txt";

    /// <summary>
    /// 번역 데이터 루트 = 모드 폴더 내부의 Translations\ (DLL 옆). %APPDATA% 폴백은 쓰지 않는다
    /// (루트 이중화로 번역이 갈라지던 문제 제거). 기존 %APPDATA% 데이터는 최초 1회 여기로 병합 이전한다.
    /// 게임 폴더가 쓰기 불가(예: Program Files 권한)면 경고만 남기고 동작은 best-effort.
    /// </summary>
    public static string Root
    {
        get
        {
            if (_rootCache != null) return _rootCache;

            string? modDir = OwnModDir();
            if (string.IsNullOrEmpty(modDir))
            {
                // 정상 환경에선 도달하지 않음(어셈블리 위치/Mod.path 모두 실패). 마지막 수단(비-%APPDATA%).
                MainFile.Logger.Warn("[Sts2ModTranslator] 모드 폴더 위치를 확인할 수 없습니다 — 번역 저장이 제한될 수 있습니다.");
                modDir = AppContext.BaseDirectory;
            }

            string chosen = Path.Combine(modDir!, "Translations");
            Directory.CreateDirectory(chosen);
            if (!TryEnsureWritable(chosen))
                MainFile.Logger.Warn(
                    $"[Sts2ModTranslator] '{chosen}' 에 쓸 수 없습니다(게임 폴더 권한). 번역이 저장되지 않을 수 있습니다.");

            _rootCache = chosen;
            MigrateFromAppData(chosen);     // 기존 %APPDATA% 작업 데이터 → 모드 폴더로 1회 병합 이전
            MigrateLegacyExtension(chosen); // 기존 .json 작업 파일 → .txt 1회 변환
            return chosen;
        }
    }

    /// <summary>이 모드 자신의 폴더(DLL/매니페스트 위치). 어셈블리 위치 → 실패 시 ModManager 의 Mod.path.</summary>
    private static string? OwnModDir()
    {
        try
        {
            string loc = typeof(TranslationStore).Assembly.Location;
            if (!string.IsNullOrEmpty(loc)) return Path.GetDirectoryName(loc);
        }
        catch { /* Location 비어있는 로드 컨텍스트 → 아래 폴백 */ }
        try
        {
            foreach (var m in MegaCrit.Sts2.Core.Modding.ModManager.GetLoadedMods())
                if (m.manifest?.id == MainFile.ModId && !string.IsNullOrEmpty(m.path))
                    return m.path;
        }
        catch { /* 모드 로드 전 등 — null */ }
        return null;
    }

    /// <summary>
    /// 이전 버전이 쓰던 %APPDATA%\Sts2ModTranslator\ 의 작업 데이터(overrides/source/author)를
    /// 모드 폴더 루트로 최초 1회 병합 이전한다. 키 단위로 비어 있지 않은 값을 보존(번역 유실 방지):
    /// 현재 모드 폴더 값이 비어 있고 %APPDATA% 에 값이 있으면 그 값을 채운다. exported\ 는 제외(스테이징).
    /// %APPDATA% 원본은 삭제하지 않는다(안전). best-effort.
    /// </summary>
    private static void MigrateFromAppData(string root)
    {
        try
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sts2ModTranslator");
            if (!Directory.Exists(appData)) return;
            if (string.Equals(Path.GetFullPath(appData).TrimEnd('\\'),
                              Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return; // 동일 경로(있을 수 없지만 방어)

            int moved = 0;
            foreach (var sub in new[] { "overrides", "source" })
            {
                string srcRoot = Path.Combine(appData, sub);
                if (!Directory.Exists(srcRoot)) continue;
                foreach (var srcFile in Directory.GetFiles(srcRoot, "*", SearchOption.AllDirectories))
                {
                    if (!srcFile.EndsWith(DataExt, StringComparison.Ordinal) &&
                        !srcFile.EndsWith(".json", StringComparison.Ordinal)) continue;
                    string rel = Path.GetRelativePath(srcRoot, srcFile);
                    // 레거시 .json → .txt 로 목적지 확장자 정규화.
                    if (rel.EndsWith(".json", StringComparison.Ordinal))
                        rel = rel.Substring(0, rel.Length - ".json".Length) + DataExt;
                    string dstFile = Path.Combine(root, sub, rel);
                    if (MergePreferNonEmpty(srcFile, dstFile)) moved++;
                }
            }
            // author 이름.
            foreach (var ext in new[] { DataExt, ".json" })
            {
                string aSrc = Path.Combine(appData, "author" + ext);
                string aDst = Path.Combine(root, "author" + DataExt);
                if (File.Exists(aSrc) && !File.Exists(aDst))
                {
                    Directory.CreateDirectory(root);
                    File.Copy(aSrc, aDst);
                }
            }
            if (moved > 0)
                MainFile.Logger.Info($"[Sts2ModTranslator] %APPDATA% 번역 데이터 {moved}개 파일을 모드 폴더로 이전.");
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Sts2ModTranslator] %APPDATA% 이전 실패(무시): {ex.Message}");
        }
    }

    /// <summary>src 의 (키→값)을 dst 로 병합. dst 값이 비어 있고 src 값이 있으면 채운다. 변경 시 true.</summary>
    private static bool MergePreferNonEmpty(string srcFile, string dstFile)
    {
        try
        {
            var src = ReadJsonRaw(srcFile);
            if (src.Count == 0) return false;
            if (!File.Exists(dstFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                var sorted = new SortedDictionary<string, string>(src, StringComparer.Ordinal);
                WriteJson(dstFile, sorted);
                return true;
            }
            var dst = ReadJsonRaw(dstFile);
            bool changed = false;
            var merged = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var k in dst.Keys.Union(src.Keys))
            {
                string dv = dst.TryGetValue(k, out var a) ? a : "";
                string sv = src.TryGetValue(k, out var b) ? b : "";
                string val = !string.IsNullOrEmpty(dv) ? dv : sv;
                merged[k] = val;
                if (val != dv) changed = true;
            }
            if (changed) WriteJson(dstFile, merged);
            return changed;
        }
        catch { return false; }
    }

    /// <summary>임의 경로의 flat {string:string} JSON 을 읽는다(병합 이전 전용). 실패 시 빈 dict.</summary>
    private static Dictionary<string, string> ReadJsonRaw(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            string text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return new();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(text, LocJson.Read) ?? new();
        }
        catch { return new(); }
    }

    /// <summary>
    /// 이전 버전이 .json 으로 저장한 작업 파일(overrides/source/리포트)을 .txt 로 1회 변환.
    /// exported\ 하위(배포용 매니페스트 등)는 건드리지 않는다. best-effort — 실패해도 무시.
    /// </summary>
    private static void MigrateLegacyExtension(string root)
    {
        foreach (var sub in new[] { "overrides", "source" })
        {
            string dir = Path.Combine(root, sub);
            if (!Directory.Exists(dir)) continue;
            try
            {
                // 열거 중 rename 으로 인한 문제 방지 — 목록을 먼저 확정.
                foreach (var json in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories))
                    RenameToDataExt(json);
            }
            catch { /* 열거 실패 무시 */ }
        }
        RenameToDataExt(Path.Combine(root, "supported_mods.json"));
    }

    private static void RenameToDataExt(string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath)) return;
            string dst = jsonPath.Substring(0, jsonPath.Length - ".json".Length) + DataExt;
            if (File.Exists(dst)) File.Delete(jsonPath); // 이미 변환됨 → 중복 .json 제거
            else File.Move(jsonPath, dst);
        }
        catch { /* 개별 파일 실패 무시 */ }
    }

    private static bool TryEnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write_test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        // 한국어/중국어 등 비ASCII 를 \uXXXX 로 이스케이프하지 않아 번역자가 그대로 편집 가능.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string SourceDir(string id, string lang) =>
        Path.Combine(Root, "source", id, lang);

    private static string OverrideDir(string id, string lang) =>
        Path.Combine(Root, "overrides", id, lang);

    public static string OverridePath(string id, string lang, string table) =>
        Path.Combine(OverrideDir(id, lang), table + DataExt);

    /// <summary>
    /// 디스크에 실제로 존재하는 (모드, 언어) override 테이블 이름. <b>모드 원문에 없는 테이블도 포함</b>한다 —
    /// 모드 제작자가 로크 파일 하나를 통째로 빠뜨린 경우, 사용자가 폴더에 <c>{table}.txt</c> 를 직접 만들어
    /// 메울 수 있어야 하기 때문. 레거시 <c>.json</c> 파일도 같은 이름으로 합쳐 돌려준다.
    /// </summary>
    public static List<string> OverrideTables(string id, string lang)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            string dir = OverrideDir(id, lang);
            if (!Directory.Exists(dir)) return new();
            foreach (var pattern in new[] { "*" + DataExt, "*.json" })
                foreach (var f in Directory.GetFiles(dir, pattern))
                {
                    string n = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
        }
        catch { /* 열거 실패 — 빈 목록 */ }
        return names.ToList();
    }

    /// <summary>
    /// baseline/{id}/{lang}/{table}.txt — 각 번역 키를 <b>마지막으로 번역했을 때의 원문 스냅샷</b>.
    /// 대상 모드가 업데이트돼 원문이 바뀌면, 여기 저장된 값과 현재 원문을 비교해 "어느 항목의 원문이
    /// 바뀌었는지"(=다시 번역해야 하는지)를 키 단위로 알아낸다. 로컬 전용 — 내보내는 팩엔 포함 안 됨.
    /// </summary>
    private static string BaselinePath(string id, string lang, string table) =>
        Path.Combine(Root, "baseline", id, lang, table + DataExt);

    /// <summary>
    /// 한 모드의 source(원문) 갱신 + override(번역칸) 템플릿 생성/증분.
    /// 기존 번역값은 보존하고, 모드 신규 키만 빈 값으로 추가한다.
    /// </summary>
    public static void EnsureTemplates(SupportedMod mod, string lang)
    {
        // 1) 원문 참조본: 모드가 동봉한 *모든* 언어를 기록(eng/esp/zhs…).
        //    한국어 번역 시 기존 중문/스페인어를 참고할 수 있게 한다. (항상 최신으로 덮어씀)
        foreach (var (refLang, tables) in mod.ByLang)
        {
            string srcDir = SourceDir(mod.Id, refLang);
            Directory.CreateDirectory(srcDir);
            foreach (var (table, dict) in tables)
                WriteJson(Path.Combine(srcDir, table + DataExt), Sorted(dict));
        }

        // 2) 번역 입력칸: eng 키 기준, 기존 번역 보존 + 신규 키만 빈 값으로 추가.
        foreach (var (table, engDict) in mod.EngByTable)
        {
            string ovrPath = OverridePath(mod.Id, lang, table);
            // JSON 이 깨진 파일은 절대 덮어쓰지 않는다(사용자 번역 유실 방지).
            // UI 가 '오류'로 표시하고, 편집기에서 고쳐 저장하면 정상화된다.
            if (File.Exists(ovrPath) && !TryReadJson(ovrPath, out _, out _)) continue;
            var existing = ReadJson(ovrPath); // 없음/빈/정상 → dict
            var merged = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in engDict.Keys)
                merged[key] = existing.TryGetValue(key, out var v) ? v : ""; // 빈 값 = 미번역
            // ★사용자가 직접 추가한 키(모드 원문에 없는 키)는 값이 있으면 보존한다 — 모드 제작자가
            //   로크 키를 오타내거나 통째로 빠뜨린 경우, 사용자가 올바른 키를 손수 넣어 메울 수 있어야
            //   한다. 예전엔 여기서 원문 키 집합으로 파일을 재작성해 그 키가 재부팅마다 사라졌다.
            //   값이 빈 여분 키는 그대로 버린다(모드에서 제거된 옛 키의 빈 껍데기 정리).
            foreach (var kv in existing)
                if (!merged.ContainsKey(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                    merged[kv.Key] = kv.Value;
            Directory.CreateDirectory(OverrideDir(mod.Id, lang));
            WriteJson(ovrPath, merged);
        }

        // 3) baseline(원문 변경 감지 기준) 시드: baseline 이 아직 없고 현재 번역이 대상 모드의 지금
        //    버전과 어긋나지 않았다면(=지금 원문 기준으로 번역됨) 현재 원문을 기준으로 스냅샷해 둔다.
        //    이후 모드가 업데이트돼 원문이 바뀌면 그 항목만 "원문 변경"으로 잡힌다.
        foreach (var (table, engDict) in mod.EngByTable)
            SeedBaselineIfInSync(mod, lang, table, engDict);
    }

    // ── 원문 변경(stale) 감지: baseline 스냅샷 ──────────────────

    /// <summary>
    /// baseline 파일이 없을 때만, 현재 번역이 대상 모드의 현재 버전과 동기 상태(또는 버전 미상)면
    /// 현재 원문을 baseline 으로 시드한다. 이미 out-of-sync 면 옛 원문을 알 수 없어 시드하지 않는다
    /// (그 경우엔 버전 태그가 대신 "낡음"을 알린다). 이후엔 저장 시점마다 변경 키만 갱신된다.
    /// </summary>
    private static void SeedBaselineIfInSync(
        SupportedMod mod, string lang, string table, IReadOnlyDictionary<string, string> source)
    {
        try
        {
            string path = BaselinePath(mod.Id, lang, table);
            if (File.Exists(path)) return; // 이미 baseline 존재 — 건드리지 않음
            string? rec = GetRecordedTargetVersion(mod.Id);
            if (rec != null && !string.IsNullOrEmpty(mod.Version) && !SameVersion(rec, mod.Version))
                return; // 이미 낡음 — 옛 원문을 알 수 없으니 시드 불가
            var ov = LoadNonEmptyOverrides(mod.Id, lang, table);
            if (ov.Count == 0) return; // 번역된 항목 없음 — baseline 불필요
            var baseline = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in ov.Keys)
                if (source.TryGetValue(key, out var s) && SupportedMod.IsTranslatable(s)) baseline[key] = s;
            if (baseline.Count > 0) WriteJson(path, baseline);
        }
        catch { /* best-effort — 시드 실패해도 번역엔 영향 없음 */ }
    }

    /// <summary>
    /// override 저장 시 baseline 을 갱신한다. 값이 <b>바뀐</b> 키만 현재 원문으로 다시 스냅샷하고
    /// (=그 키를 방금 (재)번역했다는 뜻), 값이 그대로인 키의 baseline 은 건드리지 않는다 — 다른 키를
    /// 저장했다고 해서 이 키의 "원문 변경" 표시가 사라지면 안 되기 때문. 번역을 지운 키는 제거.
    /// </summary>
    private static void UpdateBaselineOnWrite(
        string modId, string lang, string table,
        IReadOnlyDictionary<string, string> prev,
        IReadOnlyDictionary<string, string> next,
        IReadOnlyDictionary<string, string> source)
    {
        try
        {
            var baseline = ReadJson(BaselinePath(modId, lang, table));
            bool changed = false;
            foreach (var kv in next)
            {
                string key = kv.Key, nv = kv.Value ?? "";
                string pv = prev.TryGetValue(key, out var p) ? p : "";
                if (string.IsNullOrEmpty(nv))
                {
                    if (baseline.Remove(key)) changed = true;          // 번역 지움 → 기준 불필요
                }
                else if (nv != pv)
                {
                    // 방금 (재)번역함 → 현재 원문을 기준으로 스냅샷.
                    if (source.TryGetValue(key, out var s) && SupportedMod.IsTranslatable(s))
                    {
                        if (!baseline.TryGetValue(key, out var b) || b != s) { baseline[key] = s; changed = true; }
                    }
                    else if (baseline.Remove(key)) changed = true;     // 원문이 빔 → 기준 없음
                }
                // 값이 그대로면 baseline 유지(원문 변경 상태 보존).
            }
            // override 에서 사라진 키의 baseline 정리.
            foreach (var key in baseline.Keys.ToList())
                if (!next.ContainsKey(key)) { baseline.Remove(key); changed = true; }
            if (changed) WriteBaseline(modId, lang, table, baseline);
        }
        catch { /* best-effort */ }
    }

    private static void WriteBaseline(string modId, string lang, string table, Dictionary<string, string> baseline)
    {
        string path = BaselinePath(modId, lang, table);
        if (baseline.Count == 0) { ClearBaseline(modId, lang, table); return; }
        WriteJson(path, new SortedDictionary<string, string>(baseline, StringComparer.Ordinal));
    }

    private static void ClearBaseline(string modId, string lang, string table)
    {
        try { string p = BaselinePath(modId, lang, table); if (File.Exists(p)) File.Delete(p); }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// 원문이 <b>바뀐</b>(번역 당시 기준과 달라진) 번역 키 목록. 각 항목 = (키, 번역 당시 원문, 현재 원문).
    /// baseline 이 있는 키만 판정 — 없으면 '알 수 없음'으로 조용히 통과(헛경고 방지). 번역이 비어 있으면
    /// (미번역) 제외. UI 의 "원문 변경" 표시·"다음 변경 항목" 점프에 쓴다.
    /// </summary>
    public static List<(string key, string oldSource, string newSource)> StaleKeys(
        SupportedMod mod, string lang, string table)
    {
        var result = new List<(string, string, string)>();
        var baseline = ReadJson(BaselinePath(mod.Id, lang, table));
        if (baseline.Count == 0) return result;
        var source = mod.EngByTable.TryGetValue(table, out var e) ? e : new Dictionary<string, string>();
        foreach (var kv in LoadNonEmptyOverrides(mod.Id, lang, table))
        {
            if (!baseline.TryGetValue(kv.Key, out var old)) continue;   // 기준 없음 → 판단 불가
            if (!source.TryGetValue(kv.Key, out var cur) || !SupportedMod.IsTranslatable(cur)) continue;
            if (!string.Equals(old, cur, StringComparison.Ordinal)) result.Add((kv.Key, old, cur));
        }
        return result;
    }

    // ── 모드별 사용자 용어집(고유명사 고정) ─────────────────────

    /// <summary>
    /// glossary/{modId}/{lang}.txt — 이 모드·언어에서 <b>항상 이렇게 번역할 용어</b>(원문 용어 → 번역 용어).
    /// 게임 키워드 글로서리(방어도/취약…, DLL 임베디드)와 달리 <b>모드 고유명사</b>(캐릭터 이름, 그 모드만의
    /// 메커니즘)를 사용자가 직접 등록해 파일마다 표기가 흔들리지 않게 한다. Translations\ 안에 있으므로
    /// AI 에이전트가 워크스페이스에서 바로 읽는다. 로컬 전용 — 내보내는 팩엔 포함되지 않는다.
    /// </summary>
    private static string ModGlossaryPath(string modId, string lang) =>
        Path.Combine(Root, "glossary", modId, lang + DataExt);

    /// <summary>이 모드·언어의 사용자 용어집(원문 용어 → 번역 용어). 없으면 빈 dict.</summary>
    public static Dictionary<string, string> LoadModGlossary(string modId, string lang) =>
        ReadJson(ModGlossaryPath(modId, lang));

    /// <summary>사용자 용어집을 저장(빈 항목 정리·양끝 공백 제거). 비면 파일 삭제.</summary>
    public static void SaveModGlossary(string modId, string lang, IReadOnlyDictionary<string, string> terms)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in terms)
        {
            string src = (kv.Key ?? "").Trim();
            string tgt = (kv.Value ?? "").Trim();
            if (src.Length > 0 && tgt.Length > 0) sorted[src] = tgt;
        }
        string p = ModGlossaryPath(modId, lang);
        if (sorted.Count == 0) { try { if (File.Exists(p)) File.Delete(p); } catch { } return; }
        WriteJson(p, sorted);
    }

    /// <summary>
    /// 용어집 정합성 검사: 번역된 항목 중 <b>원문에 용어가 있는데 번역엔 정식 표기가 없는</b> 경우를
    /// (키, 원문용어, 기대표기)로 반환한다. 표기 불일치(예: Vulnerable 원문인데 번역에 '취약'이 없음)를
    /// 잡는다 — 기계번역이든 손번역이든 무관하게 동작(순수 문자열 대조). UI 의 "N term" 표시·점프에 쓴다.
    /// </summary>
    public static List<(string key, string term, string expected)> GlossaryIssues(
        SupportedMod mod, string lang, string table)
    {
        var result = new List<(string, string, string)>();
        var gloss = LoadModGlossary(mod.Id, lang);
        if (gloss.Count == 0) return result;
        if (!mod.EngByTable.TryGetValue(table, out var source)) return result;
        foreach (var kv in LoadNonEmptyOverrides(mod.Id, lang, table))   // 키 → 번역
        {
            if (!source.TryGetValue(kv.Key, out var src) || !SupportedMod.IsTranslatable(src)) continue;
            foreach (var g in gloss)
            {
                if (g.Value.Length == 0) continue;
                if (src.IndexOf(g.Key, StringComparison.Ordinal) >= 0
                    && kv.Value.IndexOf(g.Value, StringComparison.Ordinal) < 0)
                    result.Add((kv.Key, g.Key, g.Value));
            }
        }
        return result;
    }

    // ── 대상 모드 버전 추적(싱크 감지) ──────────────────────────

    /// <summary>대상 모드 id → 마지막으로 번역했을 때의 대상 모드 버전. 로컬 전용(내보내는 팩엔 미포함).</summary>
    private static string TargetVersionsPath() => Path.Combine(Root, "target_versions" + DataExt);

    /// <summary>
    /// 이 대상 모드를 "지금 버전 기준으로 번역했다"고 기록. 저장/자동번역/업로드 성공 시 호출한다.
    /// 이후 모드가 업데이트돼 버전이 달라지면 UI 가 "번역이 낡음"을 안내하는 기준이 된다.
    /// </summary>
    public static void RecordTargetVersion(string modId, string version)
    {
        if (string.IsNullOrEmpty(modId)) return;
        try
        {
            var map = ReadJson(TargetVersionsPath());
            map[modId] = version ?? "";
            WriteJson(TargetVersionsPath(), new SortedDictionary<string, string>(map, StringComparer.Ordinal));
        }
        catch { /* best-effort — 기록 실패해도 번역 자체엔 영향 없음 */ }
    }

    /// <summary>이 대상 모드를 마지막으로 번역했을 때 기록된 버전. 없거나 빈 값이면 null.</summary>
    public static string? GetRecordedTargetVersion(string modId)
    {
        try
        {
            var map = ReadJson(TargetVersionsPath());
            return map.TryGetValue(modId, out var v) && !string.IsNullOrEmpty(v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>대상 모드 버전 기록을 제거(전체 리셋 시). 없으면 no-op.</summary>
    public static void ClearRecordedTargetVersion(string modId)
    {
        if (string.IsNullOrEmpty(modId)) return;
        try
        {
            var map = ReadJson(TargetVersionsPath());
            if (map.Remove(modId))
                WriteJson(TargetVersionsPath(), new SortedDictionary<string, string>(map, StringComparer.Ordinal));
        }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// 두 버전 문자열이 같은지(선행 'v'·공백 무시). 어느 한쪽이 비어 있으면(버전 미상) '같음'으로 취급해
    /// 헛경고를 피한다 — 호출부는 비교 전에 현재 버전이 비어 있지 않은지 따로 확인한다.
    /// </summary>
    public static bool SameVersion(string? a, string? b)
    {
        string na = (a ?? "").Trim().TrimStart('v', 'V');
        string nb = (b ?? "").Trim().TrimStart('v', 'V');
        if (na.Length == 0 || nb.Length == 0) return true;
        return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 주어진 모드/언어의 (총 키 수, 번역된 키 수). 진행률 표시용 — 원문이 빈 키는 제외된다.
    /// 테이블별 집계를 그대로 합산해 파일 목록의 숫자와 항상 일치시킨다(집계 출처 단일화).
    /// </summary>
    public static (int total, int translated) Coverage(SupportedMod mod, string lang)
    {
        int total = 0, tr = 0;
        foreach (var table in mod.EngByTable.Keys)
        {
            var (t, n, _) = TableStatus(mod, lang, table);
            total += t; tr += n;
        }
        return (total, tr);
    }

    /// <summary>
    /// 한 테이블에 주입할 최종 dict 를 만든다. <b>실제 번역이 있는 키만</b> 담는다:
    ///   1) 로컬 override 값(비어 있지 않으면) — 사용자가 인게임 에디터로 직접 한 번역
    ///   2) 설치된 번역 모드의 값(bundled, 비어 있지 않으면)
    /// 번역이 없는 키는 <b>담지 않는다</b> — 예전엔 "모드 동봉 원본 → eng 기본값" 을 전부 다시 써 넣었지만,
    /// 그건 우리가 모르는 경로로 테이블에 들어온 현지화(게임 자체 <c>user://localization_override</c>,
    /// 모드가 런타임에 머지한 값, 우리 리더가 파싱에 실패한 파일)를 eng 원문으로 <b>덮어써 지우는</b>
    /// 결함이었다(중국어 모드가 영어로 바뀌고 Reset 으로도 안 돌아오던 제보). 번역을 비웠을 때의
    /// "원래대로 복귀" 는 <see cref="TranslationSync"/> 의 주입 장부(덮기 직전 값 스냅샷)가 담당한다.
    /// bundled 는 설치된 번역 모드가 이 (대상모드, 언어, 테이블)에 제공한 (키→값). 없으면 null/빈 dict.
    /// 키 집합을 원문(eng)으로 제한하지 <b>않는다</b> — 모드 제작자가 빠뜨리거나 오타낸 로크 키를
    /// 사용자가 직접 추가해 메울 수 있어야 하기 때문(v1.20.0 이전엔 그런 키가 조용히 버려졌다).
    /// </summary>
    public static Dictionary<string, string> BuildInjectTable(
        SupportedMod mod, string lang, string table, IReadOnlyDictionary<string, string>? bundled = null)
    {
        var ov = ReadJson(OverridePath(mod.Id, lang, table));

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in ov)
        {
            if (string.IsNullOrEmpty(kv.Value)) continue;                 // 미번역 — 원본 그대로 둔다
            // ★원문(eng)에 없는 키도 주입한다. 모드 제작자가 로크 키를 오타내거나 빠뜨려 게임에
            //   키가 그대로 노출되는 경우, 사용자가 올바른 키를 손수 추가해 메우는 유일한 방법이다.
            //   (모드에서 제거된 옛 키가 섞여 들어올 수 있으나, 게임이 쓰지 않는 키는 테이블에
            //    죽은 항목 하나로 남을 뿐이고 ApplyToTable 의 장부가 복원을 처리한다.)
            result[kv.Key] = kv.Value;                                    // 1) 로컬 번역값
        }
        if (bundled != null)
            foreach (var kv in bundled)
            {
                if (string.IsNullOrEmpty(kv.Value)) continue;
                if (result.ContainsKey(kv.Key)) continue;                 // 로컬 번역이 우선
                result[kv.Key] = kv.Value;                                // 2) 설치된 번역 모드
            }
        return result;
    }

    /// <summary>
    /// 주입 후에도 테이블에 <b>아예 없는 키</b>를 메우기 위한 원문 폴백 (키 → 원문값).
    /// 우선순위: 모드가 현재 언어를 직접 동봉했으면 그 값 → 아니면 원문(SourceLang) 값.
    ///
    /// 왜 필요한가: 모드가 <c>zhs/</c> 만 동봉했는데 게임을 다른 언어로 플레이하면, 게임의 모드 로크
    /// 머지는 <c>res://{id}/localization/{현재언어}/</c> 만 보므로 그 모드의 항목이 테이블에 <b>하나도 안 실린다</b>
    /// — 카드 이름이 <c>cards.STRIKE_X.title</c> 처럼 키 그대로 노출된다. 그 간극을 원문으로 메운다.
    ///
    /// ★호출부는 반드시 <b>테이블에 없는 키에만</b> 이 값을 쓴다(<see cref="LocTable.HasEntry"/> 거짓).
    /// 있는 키를 덮으면 게임 자체 localization_override·런타임 등록본을 지우는 v1.19.0 이전 결함으로 돌아간다.
    /// </summary>
    public static Dictionary<string, string> BuildFallbackTable(SupportedMod mod, string lang, string table)
    {
        var src = mod.EngByTable.TryGetValue(table, out var e) ? e : null;
        Dictionary<string, string>? shipped = null;
        if (mod.ByLang.TryGetValue(lang, out var byTable) && byTable.TryGetValue(table, out var st))
            shipped = st; // 모드가 현재 언어를 직접 동봉한 경우의 원본값

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (src != null)
            foreach (var kv in src)
            {
                if (shipped != null && shipped.TryGetValue(kv.Key, out var sv) && !string.IsNullOrEmpty(sv))
                    result[kv.Key] = sv;
                else if (!string.IsNullOrEmpty(kv.Value))
                    result[kv.Key] = kv.Value;
            }
        if (shipped != null)
            foreach (var kv in shipped)
                if (!string.IsNullOrEmpty(kv.Value) && !result.ContainsKey(kv.Key))
                    result[kv.Key] = kv.Value; // 원문 폴더엔 없고 현재 언어에만 있는 키
        return result;
    }

    /// <summary>
    /// override 파일에서 <b>비어 있지 않은 값만</b> (키→값)으로 읽는다. 원문 언어 편집처럼
    /// "전체 테이블을 defaults 로 재구성하지 않고, 사용자가 실제로 고친 항목만" 덮어쓸 때 쓴다.
    /// 파일 없음/빈/JSON 깨짐 → 빈 dict(=아무 것도 덮어쓰지 않음, 원문 그대로).
    /// </summary>
    public static Dictionary<string, string> LoadNonEmptyOverrides(string modId, string lang, string table)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!TryReadJson(OverridePath(modId, lang, table), out var ov, out _)) return result;
        foreach (var kv in ov)
            if (!string.IsNullOrEmpty(kv.Value)) result[kv.Key] = kv.Value;
        return result;
    }

    /// <summary>
    /// UI 파일 목록용 상태: (총 키, 번역된 키, JSON 깨짐 여부).
    /// invalid=true 면 파일을 파싱할 수 없어 번역이 적용되지 않는 상태(편집기에서 수정 필요).
    /// 번역 카운트는 템플릿(eng) 키 집합 안에서만 센다.
    /// ★원문이 빈 키는 분자·분모 <b>양쪽에서</b> 제외 — 한쪽만 빼면 100%를 넘길 수 있다.
    /// </summary>
    public static (int total, int translated, bool invalid) TableStatus(
        SupportedMod mod, string lang, string table)
    {
        var keys = mod.EngByTable.TryGetValue(table, out var e) ? e : new Dictionary<string, string>();
        int total = keys.Values.Count(SupportedMod.IsTranslatable);
        if (!TryReadJson(OverridePath(mod.Id, lang, table), out var ov, out _))
            return (total, 0, true); // JSON 형식 오류 — 적용 안 됨
        int tr = ov.Count(kv => keys.TryGetValue(kv.Key, out var src)
                                && SupportedMod.IsTranslatable(src)
                                && !string.IsNullOrEmpty(kv.Value));
        return (total, tr, false);
    }

    /// <summary>
    /// 사용자가 손수 추가한 키 수 — override 에는 값이 있는데 모드 원문(eng) 테이블엔 없는 키.
    /// 모드 제작자가 빠뜨리거나 오타낸 로크 키를 메운 항목으로, 진행률(<see cref="TableStatus"/>)의
    /// 분모(=모드 원문 키)에는 들어가지 않으므로 UI 에서 따로 센다.
    /// </summary>
    public static int CustomKeyCount(SupportedMod mod, string lang, string table)
    {
        var eng = mod.EngByTable.TryGetValue(table, out var e) ? e : null;
        if (!TryReadJson(OverridePath(mod.Id, lang, table), out var ov, out _)) return 0;
        return ov.Count(kv => !string.IsNullOrEmpty(kv.Value)
                              && (eng == null || !eng.ContainsKey(kv.Key)));
    }

    /// <summary>override 파일의 raw 텍스트(편집기 표시용). 없으면 "{}".</summary>
    public static string OverrideText(string modId, string lang, string table)
    {
        try
        {
            string p = ReadPath(OverridePath(modId, lang, table));
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : "{}";
        }
        catch { return "{}"; }
    }

    /// <summary>(키→값) dict 를 편집기 참조용 들여쓰기 JSON 문자열로. 키 정렬·비ASCII 그대로.</summary>
    public static string ToPrettyJson(IReadOnlyDictionary<string, string> dict)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in dict) sorted[kv.Key] = kv.Value;
        return JsonSerializer.Serialize(sorted, WriteOpts);
    }

    /// <summary>원본(기본 eng) 로컬라이제이션 텍스트(편집기 참조용 read-only). 없으면 "{}".</summary>
    public static string SourceText(string modId, string table, string lang = "eng")
    {
        try
        {
            string p = ReadPath(Path.Combine(SourceDir(modId, lang), table + DataExt));
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : "{}";
        }
        catch { return "{}"; }
    }

    /// <summary>
    /// 편집기 텍스트를 검증(JSON object) 후 override 로 저장. (성공여부, 오류메시지).
    /// <paramref name="source"/>(=이 테이블의 현재 원문 dict)을 주면 baseline(원문 변경 감지 기준)도
    /// 함께 갱신한다 — 값이 바뀐 키만 현재 원문으로 스냅샷. null 이면 baseline 은 건드리지 않는다.
    /// </summary>
    public static (bool ok, string error, int line, int col) SaveOverrideText(
        string modId, string lang, string table, string text,
        IReadOnlyDictionary<string, string>? source = null)
    {
        Dictionary<string, string>? d;
        try
        {
            d = JsonSerializer.Deserialize<Dictionary<string, string>>(text, LocJson.Read);
            if (d == null) return (false, "the top level of this file is not a JSON object.", 0, 0);
        }
        catch (Exception ex)
        {
            // 좌표를 함께 돌려준다 — 호출부(편집기)가 캐럿을 그 자리로 옮겨 준다.
            var e = LocJson.ToEditError(ex, text);
            return (false, e.Describe(), e.Line, e.Column);
        }
        // 저장 직전 이전 override 를 읽어 둔다(변경된 키만 baseline 을 갱신하기 위함).
        var prev = source != null ? ReadJson(OverridePath(modId, lang, table)) : null;
        try { WriteRaw(OverridePath(modId, lang, table), text); }
        catch (Exception ex) { return (false, ex.Message, 0, 0); }
        if (source != null) UpdateBaselineOnWrite(modId, lang, table, prev!, d, source);
        return (true, "", 0, 0);
    }

    /// <summary>한 테이블의 override 를 소스 키 + 빈 값으로 덮어쓴다(= 전부 원문 복귀).</summary>
    public static void ResetOverride(SupportedMod mod, string lang, string table)
    {
        var eng = mod.EngByTable.TryGetValue(table, out var e) ? e : new Dictionary<string, string>();
        var empty = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in eng.Keys) empty[k] = "";
        WriteJson(OverridePath(mod.Id, lang, table), empty);
        ClearBaseline(mod.Id, lang, table); // 번역을 지웠으니 원문 변경 기준도 제거
    }

    /// <summary>한 모드/언어의 모든 테이블 override 를 초기화.</summary>
    public static void ResetLanguage(SupportedMod mod, string lang)
    {
        foreach (var table in mod.EngByTable.Keys) ResetOverride(mod, lang, table);
    }

    /// <summary>외부 JSON 파일을 업로드: 템플릿 키는 유지하고 일치하는 값만 반영. (성공여부, 오류).
    /// <paramref name="source"/>(현재 원문 dict)을 주면 baseline(원문 변경 감지 기준)도 함께 갱신한다.</summary>
    public static (bool ok, string error) ImportInto(
        string modId, string lang, string table, string externalPath,
        IReadOnlyDictionary<string, string>? source = null)
    {
        Dictionary<string, string>? ext;
        try
        {
            ext = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(externalPath, Encoding.UTF8), LocJson.Read);
        }
        catch (Exception ex) { return (false, "could not read that file as JSON — " + ex.Message); }
        if (ext == null) return (false, "the top level of the uploaded file is not a JSON object.");

        try
        {
            var cur = ReadJson(OverridePath(modId, lang, table)); // 템플릿(키 집합) = 이전 override
            var merged = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (cur.Count > 0)
                foreach (var k in cur.Keys) merged[k] = ext.TryGetValue(k, out var v) ? v : cur[k];
            else
                foreach (var kv in ext) merged[kv.Key] = kv.Value; // 템플릿 없으면 업로드 그대로
            WriteJson(OverridePath(modId, lang, table), merged);
            if (source != null) UpdateBaselineOnWrite(modId, lang, table, cur, merged, source);
            return (true, "");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>주어진 모드/언어의 override 중 값이 비어 있지 않은 것만 테이블별로 반환.</summary>
    public static Dictionary<string, Dictionary<string, string>> LoadNonEmptyOverrides(
        SupportedMod mod, string lang)
    {
        var byTable = new Dictionary<string, Dictionary<string, string>>();
        // 모드 원문 테이블 ∪ 디스크에 있는 override 테이블 — 사용자가 직접 만든 테이블도 내보낸다.
        var tables = new SortedSet<string>(mod.EngByTable.Keys, StringComparer.Ordinal);
        foreach (var t in OverrideTables(mod.Id, lang)) tables.Add(t);
        foreach (var table in tables)
        {
            var dict = ReadJson(OverridePath(mod.Id, lang, table));
            var nonEmpty = dict.Where(kv => !string.IsNullOrEmpty(kv.Value))
                               .ToDictionary(kv => kv.Key, kv => kv.Value);
            if (nonEmpty.Count > 0) byTable[table] = nonEmpty;
        }
        return byTable;
    }

    // ── 번역 모드 내보내기(설치) ────────────────────────────────

    /// <summary>
    /// 게임의 mods\ 폴더 = 이 모드 자신의 폴더의 상위. 여기로 내보내면 곧바로 설치본이 되어
    /// 다음 부팅에 로드되고, 워크샵 업로드 대시보드도 '설치됨(installed)'으로 인식한다.
    /// 위치를 못 구하면 null.
    /// </summary>
    public static string? GameModsDir
    {
        get
        {
            string? modDir = OwnModDir();
            return string.IsNullOrEmpty(modDir) ? null : Path.GetDirectoryName(modDir); // mods\
        }
    }

    /// <summary>매니페스트 author 로 쓸 번역가 이름(세션 간 유지). 비어 있으면 "".</summary>
    public static string LoadAuthor()
    {
        try
        {
            string p = ReadPath(Path.Combine(Root, "author" + DataExt));
            return File.Exists(p) ? File.ReadAllText(p).Trim() : "";
        }
        catch { return ""; }
    }

    /// <summary>번역가 이름을 저장(다음 내보내기에 author 로 자동 사용).</summary>
    public static void SaveAuthor(string author)
    {
        try { WriteRaw(Path.Combine(Root, "author" + DataExt), (author ?? "").Trim()); }
        catch { /* best-effort */ }
    }

    /// <summary>팩 빌더에서 마지막으로 체크한 대상 모드 id 목록(세션 간 유지). 없으면 빈 목록.</summary>
    public static List<string> LoadPackSelection()
    {
        try
        {
            string p = ReadPath(Path.Combine(Root, "pack_selection" + DataExt));
            if (!File.Exists(p)) return new();
            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(p, Encoding.UTF8), LocJson.Read) ?? new();
        }
        catch { return new(); }
    }

    /// <summary>팩 빌더 체크 상태를 저장(다음 세션에 복원). 로컬 전용 — 내보내는 팩에는 포함되지 않는다.</summary>
    public static void SavePackSelection(IEnumerable<string> ids)
    {
        try { WriteRaw(Path.Combine(Root, "pack_selection" + DataExt),
            JsonSerializer.Serialize(ids.ToList(), WriteOpts)); }
        catch { /* best-effort */ }
    }

    /// <summary>마지막으로 입력한 팩 이름(세션 간 유지). 비어 있으면 "".</summary>
    public static string LoadPackName()
    {
        try
        {
            string p = ReadPath(Path.Combine(Root, "pack_name" + DataExt));
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8).Trim() : "";
        }
        catch { return ""; }
    }

    /// <summary>팩 이름을 저장(다음 내보내기 기본값).</summary>
    public static void SavePackName(string name)
    {
        try { WriteRaw(Path.Combine(Root, "pack_name" + DataExt), (name ?? "").Trim()); }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// 자동 번역(DeepL)용 API 키. 루트에 평문 저장되며 *로컬 전용* — 내보내는 번역 모드에는
    /// 포함되지 않는다(ExportMod 는 translations\ 와 매니페스트만 쓴다). 비어 있으면 "".
    /// </summary>
    public static string LoadApiKey()
    {
        try
        {
            string p = ReadPath(Path.Combine(Root, "deepl_key" + DataExt));
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8).Trim() : "";
        }
        catch { return ""; }
    }

    /// <summary>DeepL API 키를 로컬에 저장(다음 자동 번역에 재사용).</summary>
    public static void SaveApiKey(string key)
    {
        try { WriteRaw(Path.Combine(Root, "deepl_key" + DataExt), (key ?? "").Trim()); }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// 자동 번역 설정(공급자 선택 + OpenAI 호환 엔드포인트)을 읽는다.
    /// DeepL 키는 기존 파일에서 그대로 읽어 합친다 — 파일이 없던 기존 사용자도 설정 없이 계속 동작.
    /// 이 설정들은 루트 파일이므로 내보내는 번역 모드에는 포함되지 않는다(내보내기는 translations/ 만 쓴다).
    /// </summary>
    public static AutoConfig LoadAutoConfig()
    {
        var cfg = new AutoConfig { DeepLKey = LoadApiKey() };
        try
        {
            string p = ReadPath(Path.Combine(Root, "auto_provider" + DataExt));
            if (!File.Exists(p)) return cfg;
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(p, Encoding.UTF8), LocJson.Read);
            if (d == null) return cfg;

            if (d.TryGetValue("provider", out var pv)
                && string.Equals(pv, "openai", StringComparison.OrdinalIgnoreCase))
                cfg.Provider = AutoProvider.OpenAiCompatible;
            if (d.TryGetValue("baseUrl", out var b)) cfg.BaseUrl = b ?? "";
            if (d.TryGetValue("model", out var m)) cfg.Model = m ?? "";
            if (d.TryGetValue("apiKey", out var k)) cfg.ApiKey = k ?? "";
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Sts2ModTranslator] 자동 번역 설정 로드 실패(기본값 사용): {ex.Message}");
        }
        return cfg;
    }

    /// <summary>자동 번역 설정을 저장한다. DeepL 키는 기존 파일로 따로 나간다.</summary>
    public static void SaveAutoConfig(AutoConfig cfg)
    {
        SaveApiKey(cfg.DeepLKey);
        try
        {
            WriteJson(Path.Combine(Root, "auto_provider" + DataExt), new Dictionary<string, string>
            {
                ["provider"] = cfg.Provider == AutoProvider.OpenAiCompatible ? "openai" : "deepl",
                ["baseUrl"] = (cfg.BaseUrl ?? "").Trim(),
                ["model"] = (cfg.Model ?? "").Trim(),
                ["apiKey"] = (cfg.ApiKey ?? "").Trim(),
            });
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Sts2ModTranslator] 자동 번역 설정 저장 실패: {ex.Message}");
        }
    }

    /// <summary>
    /// 한 대상 모드의 (비어 있지 않은) 번역을 배포 가능한 독립 "번역 모드" 폴더로 내보낸다.
    /// 결과 레이아웃:
    ///   {destRoot}/{modId}_Translation/
    ///     {modId}_Translation.json                      — 매니페스트(dependencies: [Sts2ModTranslator])
    ///     translations/{대상id}/{lang}/{table}.txt      — 번역값(JSON 내용, 비어 있지 않은 키만)
    /// 사용자는 이 폴더를 STS2 mods\ 에 넣거나 Workshop 에 올려 배포할 수 있다.
    /// destRoot 가 null 이면 ExportRoot(%APPDATA%\...\exported), 게임 mods\ 를 주면 즉시 설치본이 된다.
    /// author 는 매니페스트 author(번역가 본인). 썸네일(image.png)은 창작마당 업로드 시 사용자가 직접 등록.
    /// 반환: (성공여부, 생성된 폴더 경로, 오류). 내보낼 번역이 하나도 없으면 실패.
    /// </summary>
    /// <summary>내보내기 시 생성되는 번역 모드의 폴더/매니페스트 id ("{원본id}_Translation").</summary>
    public static string ExportedModId(SupportedMod mod) => Sanitize(mod.Id) + "_Translation";

    /// <summary>
    /// destRoot(보통 게임 mods\)에 이미 설치된 이 번역 모드의 매니페스트 version. 설치 안 됐거나
    /// 읽기 실패면 null. UI 가 "설치됨: vX" 표기 + patch 자동 증가 제안에 쓴다.
    /// </summary>
    public static string? InstalledVersion(SupportedMod mod, string destRoot) =>
        InstalledVersionById(ExportedModId(mod), destRoot);

    /// <summary>destRoot 에 이미 설치된 번역 모드/팩(명시 id)의 매니페스트 version. 없거나 읽기 실패면 null.
    /// 단일 대상(ExportedModId)·다중 팩(ExportedPackId) 양쪽에서 쓰는 공통 조회.</summary>
    public static string? InstalledVersionById(string id, string destRoot)
    {
        try
        {
            string manifestPath = Path.Combine(destRoot, id, id + ".json");
            if (!File.Exists(manifestPath)) return null;
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(manifestPath, Encoding.UTF8), LocJson.Read);
            if (doc != null && doc.TryGetValue("version", out var v) && v.ValueKind == JsonValueKind.String)
            {
                string s = (v.GetString() ?? "").Trim();
                return string.IsNullOrEmpty(s) ? null : s;
            }
        }
        catch { /* 읽기 실패 — 미설치로 취급 */ }
        return null;
    }

    /// <summary>
    /// 설치 버전의 다음 제안값. 마지막 숫자 세그먼트를 1 올린다("1.0.0"→"1.0.1", "v1.2"→"1.3").
    /// installed 가 비어 있으면(미설치) "1.0.0". 숫자로 못 끝나면 그대로 둔다(사용자가 직접 수정).
    /// </summary>
    public static string NextVersion(string? installed)
    {
        if (string.IsNullOrWhiteSpace(installed)) return "1.0.0";
        var parts = installed.Trim().TrimStart('v', 'V').Split('.');
        if (parts.Length > 0 && int.TryParse(parts[^1], out int last))
        {
            parts[^1] = (last + 1).ToString();
            return string.Join('.', parts);
        }
        return installed.Trim();
    }

    /// <summary>
    /// 대상 모드의 언어별(비어 있지 않은) override 를 (lang, tables) 목록으로 수집. 번역이 하나도
    /// 없으면 빈 목록. ExportMod(단일)·ExportPack(다중)·팩 빌더 UI(체크박스 요약)가 공유한다.
    /// </summary>
    public static List<(string lang, Dictionary<string, Dictionary<string, string>> tables)> CollectLangs(
        SupportedMod mod)
    {
        var langs = new List<(string lang, Dictionary<string, Dictionary<string, string>> tables)>();
        foreach (var lang in AllOverrideLangs(mod.Id))
        {
            var tables = LoadNonEmptyOverrides(mod, lang);
            if (tables.Count > 0) langs.Add((lang, tables));
        }
        return langs;
    }

    public static (bool ok, string path, string error) ExportMod(
        SupportedMod mod, string author, string destRoot, string version)
    {
        try
        {
            // 1) 비어 있지 않은 번역을 가진 언어/테이블만 수집.
            var langs = CollectLangs(mod);
            if (langs.Count == 0)
                return (false, "", "내보낼 번역이 없습니다 — 먼저 한 항목 이상 번역하세요.");

            string ver = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
            string newId = Sanitize(mod.Id) + "_Translation";
            string modDir = Path.Combine(destRoot, newId);
            // 기존 내보내기는 새로 덮어쓴다(매번 최신 번역 반영). translations 하위만 청소.
            string trDir = Path.Combine(modDir, BundledTranslationScanner.FolderName, mod.Id);
            if (Directory.Exists(trDir)) Directory.Delete(trDir, recursive: true);

            var langCodes = new List<string>();
            foreach (var (lang, tables) in langs)
            {
                langCodes.Add(lang);
                foreach (var (table, dict) in tables)
                {
                    var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in dict) sorted[kv.Key] = kv.Value;
                    // 번역 데이터는 .txt 로 — 설치 시 ModManager 의 'missing id' 로그 회피.
                    WriteJson(Path.Combine(trDir, lang, table + DataExt), sorted);
                }
            }
            // 번역 기준이 된 대상 모드 버전을 팩에 동봉 → 소비자 쪽에서 "대상 모드가 업데이트됨"을 감지.
            WriteSourceVersion(trDir, GetRecordedTargetVersion(mod.Id) ?? mod.Version);

            // 2) 매니페스트.
            var manifest = new
            {
                id = newId,
                name = mod.Name + " Translation",
                author = author ?? "",
                description =
                    $"Translation pack for \"{mod.Name}\" ({string.Join(", ", langCodes)}). "
                    + "Requires the STS2 Mod Translator mod to apply.",
                version = ver,
                has_pck = false,
                has_dll = false,
                // STS2 v0.107+ 매니페스트: dependencies 는 {id, min_version} 객체 배열.
                // (옛 문자열 배열은 부팅 시 'old-style dependencies … will be removed' 경고를 띄움.)
                // min_version = 번역팩 소비 기능(BundledTranslationScanner)이 들어온 1.3.0.
                dependencies = new[] { new { id = MainFile.ModId, min_version = "1.3.0" } },
                affects_gameplay = false,
            };
            WriteRaw(Path.Combine(modDir, newId + ".json"),
                JsonSerializer.Serialize(manifest, WriteOpts));

            return (true, modDir, "");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    /// <summary>
    /// 내보낸 팩 안에 대상별로 두는 "번역 기준 대상 모드 버전" 파일명(translations/{대상id}/ 바로 아래).
    /// 언어 폴더가 아니므로 BundledTranslationScanner 의 언어 순회에 걸리지 않는다.
    /// </summary>
    public const string SourceVersionFile = "source_version" + DataExt;

    /// <summary>translations/{대상id}/ 아래에 번역 기준 버전을 기록. 버전 미상이면 쓰지 않는다.</summary>
    private static void WriteSourceVersion(string targetDir, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        try { WriteRaw(Path.Combine(targetDir, SourceVersionFile), version.Trim()); }
        catch { /* best-effort — 없으면 소비자 쪽 싱크 표시만 생략됨 */ }
    }

    /// <summary>번들 팩 폴더/매니페스트 id 접미사(복수형 — 단일 대상 내보내기의 "_Translation" 과 구별).</summary>
    public const string PackSuffix = "_Translations";

    /// <summary>사용자가 입력한 팩 이름 → 매니페스트/폴더 id. 복수형 접미사 "_Translations" 를 붙인다
    /// (단일 대상 내보내기의 "_Translation" 과 구별). 예: "My Korean Pack" → "My_Korean_Pack_Translations".</summary>
    public static string ExportedPackId(string packName) => Sanitize(packName) + PackSuffix;

    /// <summary>게임 mods\ 에 이미 설치된 번들 팩 한 개(프리셋으로 되불러오기용).</summary>
    public sealed class InstalledPack
    {
        public string PackId = "";              // 폴더/매니페스트 id ("...【_Translations")
        public string Name = "";                // 매니페스트 name(사용자가 지은 팩 이름)
        public string Version = "";             // 매니페스트 version("" 가능)
        public List<string> TargetIds = new();  // translations\{id}\ 하위 대상 모드 id 들
    }

    /// <summary>
    /// destRoot(게임 mods\)에 설치된 번들 팩(폴더명이 <see cref="PackSuffix"/> 로 끝나고 translations\ 를
    /// 가진 것)을 모두 찾아 프리셋 후보로 돌려준다. 각 팩의 대상 모드 id 는 translations\ 하위 폴더에서 역산.
    /// 이 팩들이 곧 "이전에 배포한 팩" 프리셋 — 별도 저장 파일 없이 설치 폴더 자체를 출처로 쓴다.
    /// </summary>
    public static List<InstalledPack> DiscoverInstalledPacks(string? modsDir)
    {
        var result = new List<InstalledPack>();
        try
        {
            if (string.IsNullOrEmpty(modsDir) || !Directory.Exists(modsDir)) return result;
            foreach (var dir in Directory.GetDirectories(modsDir))
            {
                string id = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(id) || !id.EndsWith(PackSuffix, StringComparison.Ordinal)) continue;
                string trRoot = Path.Combine(dir, BundledTranslationScanner.FolderName);
                if (!Directory.Exists(trRoot)) continue;

                var pack = new InstalledPack { PackId = id, Name = id };
                try
                {
                    string mf = Path.Combine(dir, id + ".json");
                    if (File.Exists(mf))
                    {
                        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                            File.ReadAllText(mf, Encoding.UTF8), LocJson.Read);
                        if (doc != null)
                        {
                            if (doc.TryGetValue("name", out var n) && n.ValueKind == JsonValueKind.String)
                                pack.Name = (n.GetString() ?? id).Trim();
                            if (doc.TryGetValue("version", out var v) && v.ValueKind == JsonValueKind.String)
                                pack.Version = (v.GetString() ?? "").Trim();
                        }
                    }
                }
                catch { /* 매니페스트 없거나 파싱 실패 — 폴더 id 를 이름으로 */ }

                try
                {
                    foreach (var td in Directory.GetDirectories(trRoot))
                    {
                        string tid = Path.GetFileName(td);
                        if (!string.IsNullOrEmpty(tid)) pack.TargetIds.Add(tid);
                    }
                }
                catch { /* translations 읽기 실패 — 대상 없음 */ }

                pack.TargetIds.Sort(StringComparer.Ordinal);
                result.Add(pack);
            }
            result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch { /* best-effort */ }
        return result;
    }

    /// <summary>
    /// 여러 대상 모드의 (비어 있지 않은) 번역을 하나의 배포 가능한 "번역 팩" 으로 묶어 내보낸다.
    /// 결과 레이아웃:
    ///   {destRoot}/{packId}/
    ///     {packId}.json                                   — 매니페스트(dependencies: [Sts2ModTranslator])
    ///     translations/{대상id}/{lang}/{table}.txt        — 각 대상 모드의 번역
    /// 소비 쪽(BundledTranslationScanner)은 이미 한 팩의 translations\ 아래 여러 {대상id} 폴더를 순회하므로
    /// 런타임 변경 없이 그대로 적용된다.
    /// 번역이 하나도 없는 모드는 건너뛴다(skipped 로 반환). 재-export 시 translations\ 전체를 새로 써
    /// 체크 해제된 모드의 데이터가 남지 않게 한다.
    /// 반환: (성공, 폴더경로, 오류, 포함된 대상 id, 건너뛴 대상 id).
    /// </summary>
    public static (bool ok, string path, string error, List<string> included, List<string> skipped) ExportPack(
        IReadOnlyList<SupportedMod> mods, string packId, string packName, string author,
        string destRoot, string version)
    {
        var included = new List<string>();
        var skipped = new List<string>();
        try
        {
            if (mods == null || mods.Count == 0)
                return (false, "", "묶을 모드를 하나 이상 선택하세요.", included, skipped);
            if (string.IsNullOrWhiteSpace(packId))
                return (false, "", "팩 이름을 입력하세요.", included, skipped);

            string ver = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
            string modDir = Path.Combine(destRoot, packId);
            // 재-export: translations\ 전체를 지우고 새로 쓴다(체크 해제한 모드 데이터 제거).
            string trRoot = Path.Combine(modDir, BundledTranslationScanner.FolderName);
            if (Directory.Exists(trRoot)) Directory.Delete(trRoot, recursive: true);

            var allLangCodes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var mod in mods)
            {
                var langs = CollectLangs(mod);
                if (langs.Count == 0) { skipped.Add(mod.Id); continue; }
                included.Add(mod.Id);
                foreach (var (lang, tables) in langs)
                {
                    allLangCodes.Add(lang);
                    foreach (var (table, dict) in tables)
                    {
                        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
                        foreach (var kv in dict) sorted[kv.Key] = kv.Value;
                        // 번역 데이터는 .txt 로 — 설치 시 ModManager 의 'missing id' 로그 회피.
                        WriteJson(Path.Combine(trRoot, mod.Id, lang, table + DataExt), sorted);
                    }
                }
                // 대상별 번역 기준 버전 동봉(소비자 쪽 싱크 감지용).
                WriteSourceVersion(Path.Combine(trRoot, mod.Id),
                    GetRecordedTargetVersion(mod.Id) ?? mod.Version);
            }

            if (included.Count == 0)
                return (false, "",
                    "선택한 모드에 내보낼 번역이 없습니다 — 먼저 한 항목 이상 번역하세요.", included, skipped);

            var names = mods.Where(m => included.Contains(m.Id)).Select(m => m.Name).ToList();
            var manifest = new
            {
                id = packId,
                name = string.IsNullOrWhiteSpace(packName) ? packId : packName.Trim(),
                author = author ?? "",
                description =
                    $"Translation pack for {included.Count} mod(s): {string.Join(", ", names)} "
                    + $"[{string.Join(", ", allLangCodes)}]. "
                    + "Requires the STS2 Mod Translator mod to apply.",
                version = ver,
                has_pck = false,
                has_dll = false,
                dependencies = new[] { new { id = MainFile.ModId, min_version = "1.3.0" } },
                affects_gameplay = false,
            };
            WriteRaw(Path.Combine(modDir, packId + ".json"),
                JsonSerializer.Serialize(manifest, WriteOpts));

            return (true, modDir, "", included, skipped);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message, included, skipped);
        }
    }

    /// <summary>해당 대상 모드의 overrides\{id}\ 아래 존재하는 언어 폴더 목록.</summary>
    private static List<string> AllOverrideLangs(string id)
    {
        string dir = Path.Combine(Root, "overrides", id);
        if (!Directory.Exists(dir)) return new();
        try
        {
            return Directory.GetDirectories(dir)
                .Select(Path.GetFileName)
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => s!)
                .ToList();
        }
        catch { return new(); }
    }

    /// <summary>모드 id 로 쓸 수 있도록 파일시스템 안전 문자만 남긴다.</summary>
    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        string r = sb.ToString();
        return string.IsNullOrEmpty(r) ? "Mod" : r;
    }

    /// <summary>지원/미지원 목록 + 진행률 리포트를 supported_mods.txt(JSON 내용)로 출력.</summary>
    public static void WriteReport(ScanResult scan, string lang)
    {
        var supported = new List<object>();
        foreach (var m in scan.Supported.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            var (total, translated) = Coverage(m, lang); // 파일 목록·패널과 같은 집계 경로
            supported.Add(new
            {
                id = m.Id,
                name = m.Name,
                version = m.Version,
                ships_langs = m.ShipsLangs.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                tables = m.EngByTable.Keys.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                keys_total = total,
                keys_translated = translated,
                coverage = total == 0 ? "n/a" : $"{(int)Math.Round(100.0 * translated / total)}%",
                edit_folder = OverrideDir(m.Id, lang),
            });
        }

        var report = new
        {
            schema = "sts2_mod_translator_report_v1",
            generated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            target_lang = lang,
            supported_count = scan.Supported.Count,
            unsupported_count = scan.CantTranslate.Count(),
            no_text_count = scan.NoText.Count(),
            supported,
            unsupported = scan.CantTranslate
                .OrderBy(m => m.Id, StringComparer.Ordinal)
                .Select(m => new { id = m.Id, name = m.Name, reason = m.Reason })
                .ToArray(),
            no_text = scan.NoText
                .OrderBy(m => m.Id, StringComparer.Ordinal)
                .Select(m => new { id = m.Id, name = m.Name })
                .ToArray(),
            // 설치된 번역 모드(Sts2ModTranslator 를 참조해 번역을 동봉한 모드)들.
            translation_packs = scan.Bundled.Providers
                .OrderBy(p => p.Id, StringComparer.Ordinal)
                .Select(p => new { id = p.Id, name = p.Name, targets = p.Targets.ToArray(), keys = p.Keys })
                .ToArray(),
        };

        WriteRaw(Path.Combine(Root, "supported_mods" + DataExt),
            JsonSerializer.Serialize(report, WriteOpts));
    }

    // ── JSON IO ─────────────────────────────────────────────────

    private static SortedDictionary<string, string> Sorted(Dictionary<string, string> d)
    {
        var s = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in d) s[kv.Key] = kv.Value;
        return s;
    }

    /// <summary>
    /// JSON 파일을 {string:string} 으로 읽기 시도.
    /// 반환 true = 정상(파일 없음/빈 파일 포함), false = JSON 형식 오류.
    /// dict 는 성공 시 내용(없음/빈 파일이면 빈 dict), error 에 실패 사유.
    /// </summary>
    private static bool TryReadJson(string path, out Dictionary<string, string> dict, out string error)
    {
        dict = new();
        error = "";
        try
        {
            path = ReadPath(path);
            if (!File.Exists(path)) return true;
            string text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return true;
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(text, LocJson.Read);
            if (d == null) { error = "최상위가 객체가 아닙니다"; return false; }
            dict = d;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static Dictionary<string, string> ReadJson(string path)
        => TryReadJson(path, out var d, out _) ? d : new();

    /// <summary>
    /// 읽기용 경로 보정: .txt 가 없고 레거시 .json 만 있으면 .json 경로를 돌려준다.
    /// (확장자 마이그레이션이 어떤 이유로 누락된 파일도 안전하게 읽기 위함.)
    /// </summary>
    private static string ReadPath(string path)
    {
        try
        {
            if (File.Exists(path) || !path.EndsWith(DataExt, StringComparison.Ordinal)) return path;
            string legacy = path.Substring(0, path.Length - DataExt.Length) + ".json";
            return File.Exists(legacy) ? legacy : path;
        }
        catch { return path; }
    }

    private static void WriteJson(string path, object dict) =>
        WriteRaw(path, JsonSerializer.Serialize(dict, WriteOpts));

    private static void WriteRaw(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
