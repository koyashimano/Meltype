// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using System.Collections.Immutable;
using System.Text;
using Meltype.Composition.Utility;
using Meltype.Detection;
using Meltype.Engine;
using Meltype.Notation;
using Meltype.Rewriting;

namespace Meltype.Composition;

/// <summary>変換を始める: 打ったものから文の案 (文節の並び) を組み立てる。英日の区切りの別案・ユーティリティ変換・登録した読み・ローマ字の再変換。キーや表示の処理は呼ばない。</summary>
internal static class ConversionStart
{
    internal static bool HasRegisteredReading(CompositionTextState text, CompositionEnv env) =>
        !text.Options.KanaInput && text.Mode == DisplayMode.Auto && CompositionText.Raw(CompositionText.Read(text, env)) is { Length: >= 2 } raw && raw.All(char.IsAsciiLetter) &&
        (env.Services.UserDictionary?.Lookup(raw.ToLowerInvariant()) is { Count: > 0 } ||
         env.Settings.ConsonantAbbreviations && env.Services.Candidates?.Lookup(raw.ToLowerInvariant()) is { Count: > 0 });

    /// <summary>ローマ字のまま入った文か (英字を含み、半角の英数字・記号・空白だけ)。</summary>
    internal static bool IsRomajiText(string text) =>
        text.Any(char.IsAsciiLetter) && text.All(c => c is >= ' ' and <= '~') && text.Trim().Length > 0;

    /// <summary>
    /// ローマ字のまま入った文を選んで変換キーを押したとき (Meltype が止まっていた・ターミナルで打った: issue #288)。
    /// Meltype の判定で日本語の所だけを日本語にした文を候補として見せ、Enter で選んだ文字と置き換える。
    /// 候補は 日本語にした文 → 選んだままの文。日本語にする所が無ければ何もしない。
    /// </summary>
    internal static void StartRomajiReconversion(CompositionState state, CompositionEnv env, ReconversionSelection selection)
    {
        var converted = ConvertRomajiText(env, selection.Text);
        if (converted == selection.Text)
        {
            Diagnostics.Log.Info("再変換: 選んだ文字に、日本語にする所がありませんでした。");
            return;
        }
        var begun = CompositionLifecycle.Begin(state, env, reconversion: selection);
        var input = CompositionLifecycle.UpdateInput(state, begun, begun with { Text = CompositionText.AppendReading(begun.Text, converted) with { Mode = DisplayMode.Hiragana } }).Input;
        CompositionLifecycle.Convert(state, input, new Conversion([new Clause.Japanese(converted, [converted, selection.Text])], ConversionTrigger.Other, preferJapanese: false));
    }

    /// <summary>
    /// ローマ字の文を、打ったときと同じ判定で日本語にする。空白で区切った語ごとに英語 / 日本語を判定し (前の語が英語かも手がかりにする)、
    /// 続く日本語の語はつなげて 1 つの文として変換する (asita no → 明日の)。英語の語は前後に空白を残す
    /// (asita no meeting de review shimasu → 明日の meeting で review します)。
    /// </summary>
    internal static string ConvertRomajiText(CompositionEnv env, string text)
    {
        var output = new StringBuilder();
        var kana = new StringBuilder();
        var englishWords = 0;
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            // 前の語が日本語でも「日本語の続き」とはしない (空白で区切って打った語なので、語の途中ではない)。
            // 英語の語が 2 語以上続いた後は、打つときと同じく英文の続き (this is + a)
            var context = TextContext.None with { PrecedingEnglish = englishWords > 0 ? true : null, PrecedingEnglishSentence = englishWords >= 2 };
            var typedEnv = CompositionText.FragmentEnv(env) with { Context = () => context };
            var segments = CompositionText.Segments(CompositionText.Typed(CompositionText.OfLetters(word), typedEnv), typedEnv);
            var shown = CompositionText.TypedSpans(segments, env);
            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                if (!segment.IsEnglish)
                {
                    kana.Append(segment.Kana);
                    continue;
                }
                // 英語の語: 前の日本語をまとめて変換してから、空白で区切って足す
                if (kana.Length > 0) output.Append(EngineClauses.Convert(env, kana.ToString(), EngineClauses.SegmentBefore(env, output.ToString()), ZenzaiUse.Prefer));
                kana.Clear();
                if (output.Length > 0 && output[^1] != ' ') output.Append(' ');
                output.Append(shown[i].Text).Append(' ');
            }
            englishWords = segments.Count > 0 && segments[^1].IsEnglish ? (segments.Count == 1 ? englishWords + 1 : 1) : 0;
        }
        if (kana.Length > 0) output.Append(EngineClauses.Convert(env, kana.ToString(), EngineClauses.SegmentBefore(env, output.ToString()), ZenzaiUse.Prefer));
        return output.ToString().TrimEnd();
    }

    /// <summary>
    /// 区切りを文節にして変換する (<see cref="EngineClauses.BuildClauses"/>)。英日の区切りの別案があれば、案によって違う部分を 1 つの文節にして、案ごとの文を候補にする。
    /// F6〜F8 でかなにして見せているときは、打った英字をすべてローマ字として読んで変換する。
    /// </summary>
    internal static CompositionScene.Converting? StartConversion(CompositionState state, CompositionInput input, CompositionEnv env, ConversionTrigger trigger = ConversionTrigger.Other, bool preferJapanese = false)
        => CompositionLifecycle.Convert(state, input, BuildConversion(input, env, trigger, preferJapanese, state.Direct));

    /// <summary>今開いている変換を変えずに、新しい文節と候補を組み立てる。背景の結果は、採用を決めてから置き換える。direct は英数 (<see cref="CompositionState.Direct"/>) か。</summary>
    internal static Conversion? BuildConversion(CompositionInput input, CompositionEnv env, ConversionTrigger trigger, bool preferJapanese, bool direct)
    {
        var asKana = input.Text.Mode is DisplayMode.Hiragana or DisplayMode.Katakana or DisplayMode.HalfWidthKatakana;
        var segments = asKana ? CompositionText.AllJapaneseSegments(CompositionText.Read(input.Text, env), env) : CompositionText.ConversionSegments(CompositionText.Read(input.Text, env), env);
        var utility = Utilities(input, env, segments, direct);
        if (utility is { Placement: UtilityPlacement.Replace }) return ReplacedByUtility(input, env, utility, trigger, preferJapanese);
        // 打った英字全体がユーザー辞書の読み (helloworld → 登録した語) か子音の略入力の読み (ast → 明日。issue #62) なら、
        // 区間に分けずに 1 つの文節にして、その語を候補の先頭にする。ローマ字として読めれば、その読みの漢字も出す (go → 後・語・碁)
        if (HasRegisteredReading(input.Text, env)) return RegisteredConversion(input, env, trigger, preferJapanese);
        // 区切りの別案があれば、別案ごとに変換した文を 1 つの文節の候補にする (issue #1737)
        var alternatives = utility is null && !asKana ? CompositionText.ConversionSegmentAlternatives(CompositionText.Read(input.Text, env), env, MaxSegmentationAlternatives) : [segments];
        var clauses = EngineClauses.BuildClauses(input, env, alternatives[0], preferJapanese, ZenzaiUse.Prefer);
        if (clauses.Count == 0) return null;
        if (alternatives.Count > 1) clauses = WithAlternativesClause([clauses, .. OtherAlternatives(input, env, alternatives, preferJapanese)], input.Text.Options.Symbols);
        if (utility is not null) clauses = [WithUtility(input, env, clauses, utility, segments[0].Kana)];
        // 変換したあとに続けて打っていたら、前に選んでいた候補を同じ読みの文節で使う。
        // 1 つのまとまりの文節 (Clause.Rewritten など) は候補の順 (末尾が元の文字) を変えずに選択だけ戻す
        clauses = [.. clauses.Select(c => !c.IsUnit && input.KeptChoices.TryGetValue(c.Reading, out var kept) && c.Built.Contains(kept) ? ClauseCandidates.Prefer(c, kept) : c)];
        // 打ち始めの ・ は、Space で / にする。
        if (CompositionText.IsSlashAtStart(CompositionText.Read(input.Text, env)) && clauses is [var slash]) clauses = [ClauseCandidates.Prefer(slash, "/")];
        var conversion = new Conversion(clauses, trigger, preferJapanese, InitialClause(env, clauses));
        foreach (var clause in clauses.Where(c => c.IsUnit))
            if (input.KeptChoices.TryGetValue(clause.Reading, out var kept) && clause.Built.Contains(kept))
                conversion = conversion.WithEdit(clause, ClauseEdit.None with { Choice = kept });
        return conversion;
    }

    /// <summary>入力全体を置き換える便利な変換 (<see cref="UtilityPlacement.Replace"/>) の、1 つの文節の変換。</summary>
    private static Conversion ReplacedByUtility(CompositionInput input, CompositionEnv env, UtilityCandidates utility, ConversionTrigger trigger, bool preferJapanese)
    {
        var fixedClause = new Clause.Fixed(utility.Reading ?? CompositionText.Raw(CompositionText.Read(input.Text, env)), utility.Reading is null, [.. utility.Candidates])
        {
            Raw = CompositionText.Raw(CompositionText.Read(input.Text, env)),
            FixedNotes = utility.Notes,
            FixedColors = utility.Colors,
            NotLearned = [.. utility.NotLearned],
        };
        var fixedConversion = new Conversion([fixedClause], trigger, preferJapanese);
        // 続けて入力する前の選択だけを復元し、候補の順 (注記と同じ順) は変えない。
        return input.KeptChoices.TryGetValue(fixedClause.Reading, out var kept) && fixedClause.Built.Contains(kept)
            ? fixedConversion.WithEdit(fixedClause, ClauseEdit.None with { Choice = kept })
            : fixedConversion;
    }

    /// <summary>打った英字全体を 1 つの文節にして、ユーザー辞書・子音の略入力の語を候補の先頭にした変換。</summary>
    private static Conversion RegisteredConversion(CompositionInput input, CompositionEnv env, ConversionTrigger trigger, bool preferJapanese)
    {
        var typedRaw = CompositionText.Raw(CompositionText.Read(input.Text, env));
        var lower = typedRaw.ToLowerInvariant();
        List<string> registered = [.. env.Services.UserDictionary?.Lookup(lower) ?? [], .. env.Settings.ConsonantAbbreviations ? env.Services.Candidates?.Lookup(lower) ?? [] : []];
        var reading = ClauseCandidates.RomajiReading(env, typedRaw);
        List<string> romaji = reading is null ? [] : ClauseCandidates.JapaneseCandidates(env, reading, null, EngineClauses.SegmentBefore(env, ""), ZenzaiUse.Prefer);
        var english = ClauseCandidates.EnglishCandidates(env, RewriteRules.Word(typedRaw, env.Rewriting));
        return new Conversion([new Clause.English(typedRaw, preferJapanese
            ? ClauseCandidates.Distinct([.. registered, .. romaji, .. english])
            : ClauseCandidates.Distinct([.. registered, .. english, .. romaji])) { Raw = typedRaw, RomajiKana = reading }], trigger, preferJapanese);
    }

    /// <summary>変換を始めたときに選ぶ文節。</summary>
    /// <summary>
    /// 変換を始めたときに選ぶ文節。打った記号だけの文節 ("kyou" の "・kyou! の !) と保護区間 ("@user" の @user。打ったままの 1 つしか候補が無い) は飛ばす
    /// (選び直したいのはたいてい中の語)。
    /// </summary>
    internal static int InitialClause(CompositionEnv env, IReadOnlyList<Clause> clauses)
    {
        var words = Enumerable.Range(0, clauses.Count).Where(i => !EngineClauses.IsSymbols(clauses[i]) && clauses[i] is not Clause.English { Built: [_] }).ToList();
        if (words.Count == 0) return env.Settings.ConversionStartsAtLastClause ? clauses.Count - 1 : 0;
        return env.Settings.ConversionStartsAtLastClause ? words[^1] : words[0];
    }

    // 変換の候補に出す英日の区切りの案の数 (いちばん良い案を含む)
    private const int MaxSegmentationAlternatives = 4;

    /// <summary>英日の区切りの案のうち 2 番目以降の文節。空になった案は除く。Zenzai には頼まない (<see cref="ConversionRequest.Zenzai"/>)。</summary>
    private static List<List<Clause>> OtherAlternatives(CompositionInput input, CompositionEnv env, IReadOnlyList<IReadOnlyList<CompositionSegment>> alternatives, bool preferJapanese) =>
        [.. alternatives.Skip(1).Select(a => EngineClauses.BuildClauses(input, env, a, preferJapanese, ZenzaiUse.MozcOnly)).Where(c => c.Count > 0)];

    /// <summary>
    /// 区切りの案ごとの文節 (先頭がいちばん良い案) の、案によって違う部分を 1 つの文節 (案の文節) にする。候補は案ごとのその部分の文
    /// (botto → botと、ボット) の後ろに、その部分が 1 つの文節の案のその文節の候補 (sushi → 寿司 の 鮨・すし)。
    /// 前後の、どの案でも同じ打鍵を同じ読みの文節にした部分は、いちばん良い案の文節のまま残す。案のない部分を、案を選ばずに文節ごとに選び直せるようにするため。
    /// 案によって違う部分の文がすべて同じなら、いちばん良い案の文節。
    /// </summary>
    private static List<Clause> WithAlternativesClause(List<List<Clause>> alternatives, SymbolStyle symbols)
    {
        var best = alternatives[0];
        var (head, tail) = SharedEnds(alternatives, symbols);
        var texts = new Dictionary<string, IReadOnlyList<Clause>>(StringComparer.Ordinal);
        foreach (var clauses in alternatives)
        {
            var middle = clauses.GetRange(head, clauses.Count - head - tail);
            texts.TryAdd(string.Concat(middle.Select(c => c.First)), middle);
        }
        if (texts.Count < 2) return best;
        var differing = best.GetRange(head, best.Count - head - tail);
        // 読みは打ったとおりのかな (英語の文節は打った英字のローマ字の読み)。打鍵が分からない文節があれば、打鍵の一部のみを Raw にしない
        var keys = differing.Select(TypedKeys).ToList();
        var choice = new Clause.Whole(string.Concat(differing.Select(c => c.IsEnglish ? c.Kana ?? c.Reading : c.Reading)), [.. texts.Keys], texts) { Raw = keys.Contains(null) ? null : string.Concat(keys) };
        choice = choice with { Built = WithSingleClauseCandidates(choice, choice.Built, null) };
        return [.. best.Take(head), choice, .. best.TakeLast(tail)];
    }

    /// <summary>
    /// 区切りの案のすべてで、先頭 (head) と末尾 (tail) から同じ打鍵を同じ読みの文節にした文節の数。どの案にも、間に 1 つ以上の文節を残す。
    /// 文字はいちばん良い案のみ Zenzai に頼むので、案どうしで違うことがある。比べない。
    /// 打った記号は、案の中の文字で表記が決まる (<see cref="EngineClauses.WithSymbolWidths"/>) ので、最初の候補も比べる。案の文節の外に残すと、案を選び直しても表記が変わらない。
    /// </summary>
    private static (int Head, int Tail) SharedEnds(List<List<Clause>> alternatives, SymbolStyle symbols)
    {
        var shortest = alternatives.Min(c => c.Count);
        bool Same(Func<List<Clause>, Clause> pick)
        {
            var first = pick(alternatives[0]);
            return TypedKeys(first) is { } keys &&
                alternatives.All(c => pick(c) is var clause && clause.IsEnglish == first.IsEnglish && clause.Reading == first.Reading && TypedKeys(clause) == keys &&
                    (!(EngineClauses.IsPairedSymbol(first) || EngineClauses.IsTypedSymbols(first, symbols)) || clause.First == first.First));
        }
        var head = 0;
        while (head < shortest - 1 && Same(c => c[head])) head++;
        var tail = 0;
        while (head + tail < shortest - 1 && Same(c => c[^(tail + 1)])) tail++;
        return (head, tail);
    }

    /// <summary>文節の打鍵 (英語の文節は読みが打った英字)。分からなければ null。</summary>
    private static string? TypedKeys(Clause clause) => clause.IsEnglish ? clause.Reading : clause.Raw;

    /// <summary>
    /// 案の文節の候補 candidates の後ろに、文節が 1 つの案のその文節の候補を足した並び。
    /// expansions は変換の変換エンジンの一覧 (案の中の文節の一覧を開いていれば、その一覧の候補を足す)。
    /// 短い読みの候補は追加しない (選んでも縮められず、残りの読みが消える)。
    /// </summary>
    internal static List<string> WithSingleClauseCandidates(Clause.Whole choice, IReadOnlyList<string> candidates, ImmutableDictionary<Clause, ClauseExpansion>? expansions) =>
        ClauseCandidates.Distinct([.. candidates, .. choice.Alternatives.Values.Where(c => c is [_]).SelectMany(c => new ChosenClause(c[0], ClauseEdit.None, expansions).FullLength)]);

    /// <summary>
    /// 案の文節 (<see cref="Clause.Whole"/>) を、選んでいる案の文節に分ける (<see cref="Split"/>)。文節ごとに候補を選び直す・区切りを動かす・確定する前に呼ぶ。
    /// 選んでいた文節は、分けた文節の先頭か、元の文節のまま。案の文節がなければ何もしない (conversion をそのまま返す)。
    /// 分けたら、後から届いた変換エンジンの答えで案の文節に戻さない (<see cref="ConversionEdits.Resized"/>)。
    /// </summary>
    internal static Conversion SplitAlternatives(Conversion conversion)
    {
        // どの案にもない文 (打ち始めの ・ を Space で / にした文) を選んでいれば、分けずに学習しない文節にする
        foreach (var clause in conversion.ChosenClauses)
        {
            if (clause.Clause is Clause.Whole whole && SelectedAlternative(whole, clause) is null && !clause.NotLearned.Contains(clause.Text))
                conversion = conversion.Replace(whole, whole with { NotLearned = whole.NotLearned.Add(clause.Text) });
        }
        var split = conversion.ChosenClauses.Select(Split).ToList();
        var chosen = split.SelectMany(c => c).ToList();
        List<Clause> clauses = [.. chosen.Select(c => c.Clause)];
        if (clauses.SequenceEqual(conversion.Clauses)) return conversion;
        return conversion with
        {
            Clauses = clauses,
            Edits = conversion.Edits with
            {
                Selected = split.Take(conversion.Selected).Sum(c => c.Count),
                Resized = true,
                // ほかの文節の操作は同じまま
                Clauses = conversion.Edits.Clauses.SetItems(chosen.Select(c => KeyValuePair.Create(c.Clause, c.Edit))),
            },
        };
    }

    /// <summary>
    /// 文節を、選んでいる案の文節にする。案の文節でなければその文節のみ。文節が 1 つの案の候補を選んでいれば、その文節でその候補を選ぶ。
    /// どの案にもない文を選んでいれば、その文節のみ。
    /// </summary>
    private static IReadOnlyList<ChosenClause> Split(ChosenClause clause)
    {
        if (clause.Clause is not Clause.Whole whole || SelectedAlternative(whole, clause) is not { } clauses) return [clause];
        if (!whole.Alternatives.ContainsKey(clause.Text) && clauses is [var single])
            return [new ChosenClause(single, ClauseEdit.None with { Choice = clause.Text, Changed = clause.Changed }, clause.Expansions)];
        return [.. clauses.Select(c => new ChosenClause(c, ClauseEdit.None, clause.Expansions))];
    }

    /// <summary>
    /// 案の文節で選んでいる案の文節。文節が 1 つの案の候補を選んでいれば、その文節。どの案にもない文なら null。
    /// </summary>
    private static IReadOnlyList<Clause>? SelectedAlternative(Clause.Whole clause, ChosenClause choice) =>
        clause.Alternatives.TryGetValue(choice.Text, out var clauses) ? clauses
        : clause.Alternatives.Values.FirstOrDefault(c => c is [var only] && new ChosenClause(only, ClauseEdit.None, choice.Expansions).FullLength.Contains(choice.Text));

    /// <summary>文節の読み (英語の文節は打った英字)。案の文節は、選んでいる案の読み。</summary>
    internal static string Reading(ChosenClause clause) =>
        clause.Clause is Clause.Whole whole && SelectedAlternative(whole, clause) is { } selected ? string.Concat(selected.Select(c => c.Reading)) : clause.Reading;

    /// <summary>入力の全体に一致したユーティリティ変換の候補。一致しなければ null。</summary>
    private static UtilityCandidates? Utilities(CompositionInput input, CompositionEnv env, IReadOnlyList<CompositionSegment> segments, bool direct)
    {
        var reading = segments is [{ IsEnglish: false, Kana.Length: > 0 } only] ? only.Kana : null;
        return UtilityConversions.Convert(UtilityInputOf(input, env, reading, direct));
    }

    /// <summary>
    /// ユーティリティ変換に渡す入力。reading は入力の全体が日本語の区間 1 つのときの読み (それ以外は null)。
    /// direct は英数 (<see cref="CompositionState.Direct"/>) か。
    /// </summary>
    internal static UtilityInput UtilityInputOf(CompositionInput input, CompositionEnv env, string? reading, bool direct)
    {
        var context = new UtilityContext(env.Settings, env.Services.Now(), env.Clipboard, env.NowPlaying, env.Services.GitHubTitles(), env.OtherTipVersion, env.Context().PrecedingText);
        return new UtilityInput(CompositionText.Read(input.Text, env), reading, direct, context);
    }

    /// <summary>
    /// 読み全体を 1 つの文節にして、普通の変換の候補のかなの後ろ (絵文字・打ったままの英字より前) に、ユーティリティ変換の候補を足す
    /// (Prepend なら普通の変換の候補の前に足して、最初の候補にする)。
    /// 変換エンジンが文節を分けたら (じこうの|あいさつ)、読み全体をその文節だけで変換し直す。
    /// </summary>
    private static Clause WithUtility(CompositionInput input, CompositionEnv env, List<Clause> clauses, UtilityCandidates utility, string reading)
    {
        var clause = clauses is [var only] && only.Reading == reading ? only : WholeClause(input, env, clauses, reading);
        var built = clause.Built.ToList();
        var rankingKeys = clause.UtilityRankingKeys;
        var leading = clause.Leading;
        var katakana = CompositionText.ToKatakana(reading);
        var at = utility.Placement == UtilityPlacement.Prepend ? 0
            : new[] { reading, katakana, CompositionText.ToHalfWidthKatakana(katakana) }.Max(built.IndexOf) + 1;
        if (at == 0 && utility.Placement != UtilityPlacement.Prepend) at = built.Count;
        foreach (var text in utility.Candidates)
        {
            if (built.Contains(text)) continue;
            built.Insert(at++, text);
            if (utility.RankingKeys.TryGetValue(text, out var key)) rankingKeys = rankingKeys.Add((text, key));
        }
        // 2 回以上選んだ書式のうち、いちばん多く選んだ書式の候補を 2 番目に上げる
        if (env.Services.UtilityFormats is { } formats && rankingKeys
                .SelectMany(pair => pair.Formats.Select(format => (pair.Text, Count: formats.Get(format.Id).FirstOrDefault(c => c.Word == format.Format).Count)))
                .DefaultIfEmpty().MaxBy(c => c.Count) is { Count: >= 2, Text: var ranked })
        {
            built.Remove(ranked);
            built.Insert(1, ranked);
            leading = 2;
        }
        if (utility.Placement == UtilityPlacement.Prepend) leading = at;
        return clause with { Built = built, UtilityRankingKeys = rankingKeys, Leading = leading, NotLearned = clause.NotLearned.Union(utility.NotLearned) };
    }

    private static Clause WholeClause(CompositionInput input, CompositionEnv env, List<Clause> clauses, string reading)
    {
        Clause clause = new Clause.Japanese(reading, ClauseCandidates.JapaneseCandidates(env, reading, string.Concat(clauses.Select(c => c.First)), null, ZenzaiUse.Prefer)) { Raw = CompositionText.Raw(CompositionText.Read(input.Text, env)) };
        // 文の中の文節と同じく、文脈の手がかりか、前に選び直した語を最初の候補にする (ConvertWithEngine)
        var surrounding = EngineClauses.CueBefore(env) + EngineClauses.EnglishInComposition(input, env) + (env.Context().FollowingText ?? "");
        if ((env.Services.ContextRules?.Choose(reading, surrounding, clause.First, text => EngineClauses.Standalone(env, text)) ?? env.Learning.LearnedConversion(reading)) is { } preferred)
            clause = ClauseCandidates.Prefer(clause, preferred);
        return ClauseCandidates.WithTypedCandidates(input, env, EngineClauses.KeepTypedSymbols(input, clause, reading));
    }

    /// <summary>
    /// 選択中の確定済みの文字と、その読み。ローマ字のまま入った文 (kyouhaiitenki) は、読みにせずにそのまま渡す (Meltype の判定で日本語にする: issue #288)。
    /// 読みの句読点は 、。 にする。
    /// </summary>
    internal static ReconversionSelection? ReconversionSelectionNow(CompositionEnv env)
    {
        if (env.Selection is not { Length: > 0 } text) return null;
        var reading = IsRomajiText(text) ? text : env.ReadingOf(text) is { } read ? NotationRules.Read(read, env.Settings.Punctuation) : null;
        return reading is { Length: > 0 } ? new ReconversionSelection(text, reading) : null;
    }
}
