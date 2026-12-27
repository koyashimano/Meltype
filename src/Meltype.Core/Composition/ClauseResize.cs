// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using Meltype.Conversion;
using Meltype.Conversion.Engines;
using Meltype.Libraries.Chars;
using Meltype.Notation;

namespace Meltype.Composition;

/// <summary>変換中に文節の区切りを動かし (Shift+←→)、区切り直した文節を読み直す。</summary>
internal static class ClauseResize
{
    /// <summary>
    /// Shift+→ / Shift+←: 選択中の文節を 1 文字伸ばす / 縮める。はみ出した・空いた分は次の文節とやり取りし、
    /// 変わった文節は読みから変換し直す。
    /// 英語の文節との区切りを動かすときは、英語の文節を打ったローマ字のかなで日本語の文節に読み直してからやり取りする
    /// (みー|thin|ぐ の みー を伸ばす → みーて|ぃん|ぐ)。縮めて空いた分は、後ろが英語の文節なら英語の文節はそのままにして間に新しい文節を作る。
    /// </summary>
    internal static Conversion Resize(CompositionInput input, Conversion conversion, CompositionEnv env, int delta)
    {
        // 案の文節を分け、縮めた文節の長さを決める。区切りを動かさないときは、分ける前の変換を返す (ほかの文節にある案の文節も分けない)
        var original = conversion;
        conversion = FixClauseLength(ConversionStart.SplitAlternatives(conversion));
        var clauses = conversion.Clauses.ToList();
        var selected = conversion.Selected;
        var current = clauses[selected];
        var next = selected + 1 < clauses.Count ? clauses[selected + 1] : null;
        // 1 つのまとまりの文節 (ユーティリティ変換の Replace の空の括弧のペア・書き換えた文節) は、区切りを動かさない。書き換えた文節には、前の文節を伸ばしても食い込まない。
        // 動かさないときは区切りを動かしたことにしない (後から届いた答えを当て続ける)
        if (current.IsUnit || delta > 0 && next is Clause.Rewritten) return original;
        conversion = conversion with { Edits = conversion.Edits with { Resized = true } };
        if (Unmovable(current, next, delta)) return conversion;

        var currentReading = current.IsEnglish ? current.Kana! : current.Reading;
        // 縮めて空いた分は、後ろが記号・書き換えた文節・英語の文節なら、その文節はそのままにして間に新しい文節を作る
        if (delta < 0 && next is not null && (IsFixed(next) || next is Clause.Rewritten || next.IsEnglish)) next = null;
        var nextReading = next is null ? "" : next.IsEnglish ? next.Kana! : next.Reading;

        // 英語との区切りが 1 音の途中にあると (pond|あし の da)、別々に読んだかなをつないでも打った語にならない (ぽんdあし) ので、まとめて読み直す (issue #2230)
        var reading = ReadTogether(input, clauses, env, selected, next is null ? 1 : 2) ?? currentReading + nextReading;
        var kept = currentReading.AsSpan().CommonPrefixLength(reading);
        var boundary = delta > 0 ? Math.Min(kept + 1, reading.Length) : Math.Min(kept, currentReading.Length - 1);
        if (boundary == 0) return conversion;
        return Rebuild(input, conversion, env, clauses, selected, next is not null, reading, boundary);
    }

    /// <summary>
    /// 区切りを動かせないか。英語の文節を日本語に読み直せないときは、英語の文節を読み直さずにそのままにする。
    /// 打った句読点と記号は、いつもそれだけの文節 (SplitAtMarks・ConvertJapaneseSegment) のままにする。
    /// </summary>
    private static bool Unmovable(Clause current, Clause? next, int delta) =>
        current.IsEnglish && !CanReadAsJapanese(current) || IsFixed(current) ||
        delta > 0 && (next is null || IsFixed(next) || next.IsEnglish && !CanReadAsJapanese(next));

    /// <summary>打った句読点だけの文節か、打った記号の文節。</summary>
    private static bool IsFixed(Clause clause) => IsMarks(clause) || EngineClauses.IsSymbols(clause);

    /// <summary>
    /// 選んでいる文節を reading[..boundary] で、残りを次の文節として変換し直した変換。joinsNext なら、次の文節の読みも reading に入れて読み直した。
    /// 読み直した文節の打った記号の幅も、文節を作るときと同じく並び全体で決める。
    /// </summary>
    private static Conversion Rebuild(CompositionInput input, Conversion conversion, CompositionEnv env, List<Clause> clauses, int selected, bool joinsNext, string reading, int boundary)
    {
        clauses[selected] = Reconvert(input, clauses, conversion, env, selected, reading[..boundary]);
        if (joinsNext) clauses.RemoveAt(selected + 1);
        if (boundary < reading.Length) clauses.Insert(selected + 1, Reconvert(input, clauses, conversion, env, selected + 1, reading[boundary..]));
        var decided = EngineClauses.WithSymbolWidths(input.Text, env, clauses);
        for (var i = 0; i < clauses.Count; i++)
            if (!conversion.Clauses.Contains(clauses[i])) clauses[i] = decided[i];
        var reconverted = clauses.Where(c => !conversion.Clauses.Contains(c)).ToHashSet();
        return RestoreRaw(input, conversion with { Clauses = clauses }, env, reconverted);
    }

    /// <summary>
    /// 選んでいる文節の読みを、読み全体の先頭から length 文字にする。縮めるなら、縮める前と同じ候補の一覧を持つ新しい文節と、残りの読みの文節にする。
    /// 読み全体なら、残りの文節を消して縮める前の文節に戻す。前の文節は書き換えない (縮める前に戻れるのは、そのまま残しているため)。
    /// </summary>
    internal static Conversion WithClauseLength(CompositionInput input, Conversion conversion, CompositionEnv env, int length)
    {
        var selected = conversion.Selected;
        var current = conversion.Clauses[selected];
        if (length == current.Reading.Length) return conversion;
        var clauses = conversion.Clauses.ToList();
        if (current.ShrunkFrom is { } shrunk) clauses.Remove(shrunk.Remainder);
        var whole = current.ShrunkFrom?.Whole ?? current;
        clauses[selected] = whole;
        if (length == whole.Reading.Length) return conversion with { Clauses = clauses };

        // 候補を選んでいる途中なので、残りの読みは Zenzai を待たずに変換する
        clauses.Insert(selected + 1, Reconvert(input, clauses, conversion, env, selected + 1, whole.Reading[length..], quick: true));
        // ほかの文節は前の変換と同じものなので、新しい 2 つの文節のみ打った英字を入れる。残りの読みの文節には、区切りを動かしたときと同じ候補を追加する
        // 変換エンジンの答えは、読み全体の答えを残さず、縮めた読みのものにする。ShorterCandidates は読みの長さごとに変換エンジンの答えを先に返すので、その長さの最初の候補。
        // 読み全体の候補の一覧 (EngineCandidates) も残さない (区切りを変えた文節と同じく、一覧を作り直すときは縮めた読みで変換する)
        // 短い候補は日本語の文節にのみ出すので、whole は日本語の文節
        var expansion = conversion.Expansions[whole];
        var engine = expansion.Candidates.First(c => expansion.Lengths.GetValueOrDefault(c) == length);
        Clause part = (Clause.Japanese)whole with { Reading = whole.Reading[..length], EngineAnswer = engine, EngineCandidates = null };
        clauses[selected] = part;
        var raws = Raws(input, clauses, env);
        var rest = ClauseCandidates.WithTypedCandidates(input.Text, env, clauses[selected + 1] with { Raw = raws?[selected + 1] });
        part = part with { Raw = raws?[selected], Leading = 0, ShrunkFrom = new ShrunkFrom(whole, rest) };
        (clauses[selected], clauses[selected + 1]) = (part, rest);
        // 縮める前の一覧を引き継ぐ (ないと、縮めた読みの候補の一覧を頼んでしまい、読み全体の候補に戻れない)。whole の一覧も、戻るときのために残す
        return conversion with { Clauses = clauses, Expansions = conversion.Expansions.SetItem(part, conversion.Expansions[whole]) };
    }

    /// <summary>
    /// 縮めた文節から別の文節に移る (区切りを動かす・F6〜F10 などで選ぶ) とき: 縮めた長さで決める。候補は今の長さのもののみを残し、
    /// 次にこの文節を選んだときに、今の読みで候補を取り直す。区切りを動かしたのと同じ (<see cref="ConversionEdits.Resized"/>)。縮めていなければ何もしない。
    /// </summary>
    internal static Conversion FixClauseLength(Conversion conversion)
    {
        var chosen = conversion.SelectedClause;
        if (chosen.Clause.ShrunkFrom is null) return conversion;
        var clause = new Clause.Japanese(chosen.Reading, [.. chosen.Candidates.Where(c => chosen.LengthOf(c) == chosen.Reading.Length)]) { EngineAnswer = chosen.Engine, Raw = chosen.Raw, NotLearned = chosen.NotLearned };
        var clauses = conversion.Clauses.ToList();
        clauses[conversion.Selected] = clause;
        // Added は縮める前の読みのものなので、引き継がない
        return (conversion with { Clauses = clauses, Edits = conversion.Edits with { Resized = true } }).WithEdit(clause, chosen.Edit with { Added = [] });
    }

    /// <summary>
    /// 文節の区切りを動かすと Reconvert が Raw を消すので、文節ごとの打った英字を取り直す (F9 / F10 が選んだ文節だけに効くのに要る)。
    /// 英語の文節は Kana (打った英字をローマ字として読んだかな) の長さ分、日本語の文節は Reading の長さ分を、文全体のかなの上で数える。
    /// 英語の文節に Kana が無い (保護区間など) ときは位置が決まらないので、取り直さない。
    /// 読み直した文節 reconverted には、打った英字が決まってから、文節を作るときと同じ候補 (<see cref="ClauseCandidates.WithTypedCandidates"/>) を足す。
    /// </summary>
    private static Conversion RestoreRaw(CompositionInput input, Conversion conversion, CompositionEnv env, HashSet<Clause> reconverted)
    {
        var clauses = conversion.Clauses;
        var raws = Raws(input, clauses, env);
        for (var i = 0; i < clauses.Count; i++)
        {
            var clause = raws is not null && !clauses[i].IsEnglish ? clauses[i] with { Raw = raws[i] } : clauses[i];
            if (reconverted.Contains(clauses[i])) clause = ClauseCandidates.WithTypedCandidates(input.Text, env, clause);
            if (clause.Raw != clauses[i].Raw || !clause.Built.SequenceEqual(clauses[i].Built) || !clause.Translations.SetEquals(clauses[i].Translations))
                conversion = conversion.Replace(clauses[i], clause);
        }
        return conversion;
    }

    private static IReadOnlyList<string?>? Raws(CompositionInput input, IReadOnlyList<Clause> clauses, CompositionEnv env) =>
        clauses.Any(c => c.IsEnglish && c.Kana is null) ? null
        : TypedText.Of(input.Text, env).RawForKanas([.. clauses.Select(c => c.IsEnglish ? c.Kana! : c.Reading)]);

    /// <summary>index から count 個の文節の打った英字を、まとめてローマ字として読んだかな。打った英字の分からない文節 (1 音の途中で区切った文節) があれば null。</summary>
    private static string? ReadTogether(CompositionInput input, List<Clause> clauses, CompositionEnv env, int index, int count)
    {
        // 英語の文節の読みは、打った英字
        var raws = clauses.Take(index + count).Select(c => c.IsEnglish ? c.Reading : c.Raw).ToList();
        if (raws.Any(raw => raw is null)) return null;
        return TypedText.Of(input.Text, env).KanaForSegment(
            [new(IsEnglish: false, "", string.Concat(raws.Take(index))), new(IsEnglish: false, "", string.Concat(raws.Skip(index)))], 1);
    }

    private static bool IsMarks(Clause clause) => !clause.IsEnglish && clause.Reading.All(ComposedText.IsMark);

    private static bool CanReadAsJapanese(Clause clause) => clause is { IsEnglish: true, Kana: { } kana } && kana.Any(KanaChars.IsKana);

    /// <summary>
    /// index の文節を、読み reading だけで変換し直した新しい日本語の文節にする (選んでいた候補や、前の読みの変換結果は引き継がない)。
    /// 文脈は、変換ボックスの中でその文節より前に見えている文字まで。
    /// 候補の一覧は文節を選んだときに新しい読みで取り直し、打った英字は RestoreRaw が取り直す。
    /// </summary>
    /// <param name="quick">
    /// Zenzai を使わず、文脈なしのその読みのみで変換する (待たせたくないとき)。<see cref="ConversionUse.Standalone"/> で頼み、変換サービスが Mozc のみで変換する。
    /// 打った英字は呼び出し元 (WithClauseLength) が入れる。
    /// </param>
    private static Clause Reconvert(CompositionInput input, List<Clause> clauses, Conversion conversion, CompositionEnv env, int index, string reading, bool quick = false)
    {
        var before = quick ? null : EngineClauses.SegmentBefore(env, string.Concat(clauses.Take(index).Select(c => conversion.Chosen(c).Text)));
        var (converted, zenzai) = EngineClauses.ConvertWithAttribution(env, reading, before, quick ? ConversionUse.Standalone : ConversionUse.Sentence);
        Clause clause = new Clause.Japanese(reading, ClauseCandidates.CandidateList(env, reading, inContext: null, standalone: converted))
        {
            EngineAnswer = converted,
            Zenzai = zenzai,
        };
        if (env.LearnedConversion(clause.Reading, input.Text) is { } learned) clause = ClauseCandidates.Prefer(clause, learned);
        return EngineClauses.KeepTypedSymbols(input.Text, clause, clause.Reading);
    }
}
