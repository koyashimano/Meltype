// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using System.Collections.Immutable;
using Meltype.Conversion;
using Meltype.Libraries.Chars;
using Meltype.Notation;

namespace Meltype.Composition;

/// <summary>変換中の文節の候補の選択: 一覧を開く (変換エンジンの一覧を入れる)、次の候補・ページに進む、候補を選ぶ。</summary>
internal static class CandidateChoice
{
    /// <summary>候補の一覧の 1 ページの数 (変換ボックス・Linux の候補の一覧と合わせる)。数字キー 1〜9 でこのページの中から選ぶ。</summary>
    internal const int CandidatePageSize = 9;

    /// <summary>今の変換で、候補の一覧を見せるか。</summary>
    internal static bool CandidatesVisible(Conversion conversion, CompositionEnv env) => conversion.CandidatesShown || !env.Services.CandidatesOnSecondSpace();

    /// <summary>候補の一覧の次 (前) のページの最初の候補を選ぶ。最後のページの次は最初のページに戻る。</summary>
    internal static Conversion NextCandidatePage(CompositionInput input, Conversion conversion, CompositionEnv env, int step)
    {
        // 一覧を出す前は、Space・↓ と同じく一覧を出して次 (前) の候補にする (見ていないページに飛ばない)
        if (!CandidatesVisible(conversion, env)) return NextCandidate(input, conversion, env, step);
        if (!conversion.SelectedClause.IsEnglish) conversion = ExpandSelected(conversion, env);
        var clause = conversion.SelectedClause;
        var candidates = clause.Candidates;
        var pages = (candidates.Count + CandidatePageSize - 1) / CandidatePageSize;
        if (pages <= 1) return conversion;
        var page = (Math.Max(0, clause.Index) / CandidatePageSize + step + pages) % pages;
        return Choose(input, conversion, env, candidates[page * CandidatePageSize]);
    }

    internal static Conversion NextCandidate(CompositionInput input, Conversion conversion, CompositionEnv env, int step)
    {
        conversion = ExpandSelected(conversion, env) with { CandidatesShown = true };
        var clause = conversion.SelectedClause;
        var candidates = clause.Candidates;
        return Choose(input, conversion, env, candidates[(clause.Index + step + candidates.Count) % candidates.Count]);
    }

    /// <summary>
    /// 選んでいる文節で text を選び直す (確定したら学習する)。打った対になる記号の文節なら、選び直していない対の相手を同じ形にする
    /// (" を半角にしたら閉じの ” も "、「 の文節で 『 にしたら閉じの 」 も 』、″ のような組の決まらない記号なら相手は選び直す前の文字: <see cref="NotationRules.Show"/>)。
    /// 相手の文節も選び直していたら、相手は選んだ文字のまま (開きで 『 を選んでから閉じで 」 を選ぶと 『…」)。
    /// 文節は text の読みの長さに合わせる (<see cref="ClauseResize.WithClauseLength"/>)。
    /// </summary>
    internal static Conversion Choose(CompositionInput input, Conversion conversion, CompositionEnv env, string text)
    {
        // 対の相手が案の文節の中にあると同じ表記にできないので、先に分ける
        if (EngineClauses.IsPairedSymbol(conversion.SelectedClause.Clause)) conversion = ConversionStart.SplitAlternatives(conversion);
        var chosen = conversion.SelectedClause;
        conversion = ClauseResize.WithClauseLength(input, conversion, env, chosen.LengthOf(text));
        var clause = conversion.SelectedClause.Clause;
        // Added も、縮めた文節と縮める前の文節の間で引き継ぐ (候補の一覧を同じにする)
        conversion = conversion.WithEdit(clause, chosen.Edit with { Choice = text, Changed = true });
        return EngineClauses.IsPairedSymbol(clause) ? MatchPairedSymbols(input, conversion, env) : conversion;
    }

    /// <summary>
    /// 打った対になる記号の文節で選び直した文字に、選び直していない対の相手を合わせる (<see cref="EngineClauses.WithSymbolWidths"/>)。
    /// </summary>
    internal static Conversion MatchPairedSymbols(CompositionInput input, Conversion conversion, CompositionEnv env)
    {
        var edits = conversion.Edits;
        var clauses = conversion.Clauses;
        var decided = EngineClauses.WithSymbolWidths(input.Text, env, clauses, c => edits.Of(c).Choice);
        for (var i = 0; i < clauses.Count; i++)
        {
            var clause = decided[i];
            if (ReferenceEquals(clause, clauses[i])) continue;
            conversion = conversion.Replace(clauses[i], clause);
            // 一覧を開いたことのある文節は一覧の先頭を見せるので、一覧の先頭も相手に合わせた文字にする
            if (conversion.Expansions.TryGetValue(clause, out var expansion))
                conversion = conversion with { Expansions = conversion.Expansions.SetItem(clause, expansion with { Candidates = ClauseCandidates.MoveToFront(expansion.Candidates, clause.First) }) };
        }
        return conversion;
    }

    /// <summary>
    /// 変換中に文節を選んだときに、変換エンジンの候補の一覧 (はし → 橋 端 箸 …) を足す (<see cref="ClauseCandidates.WithEngineCandidates"/>)。
    /// 打つたびには呼ばない (時間がかかることがあるため。ライブ変換では呼ばない)。今選んでいる候補はそのまま選んだ状態にする。
    /// </summary>
    internal static Conversion ExpandSelected(Conversion conversion, CompositionEnv env)
    {
        var clause = conversion.SelectedClause;
        if (clause.Expansion is not null) return conversion;
        var expanded = Expand(env, conversion, clause);
        // 選んでいた候補が並びから消えたら (入力欄に出る文字が同じ候補をまとめた)、最初の候補を選ぶ
        return clause.Edit.Choice is { } choice && !expanded.SelectedClause.Candidates.Contains(choice)
            ? expanded.WithEdit(clause.Clause, clause.Edit with { Choice = null })
            : expanded;
    }

    /// <summary>chosen の文節に、変換エンジンの一覧を入れた並びを持たせた変換 (<see cref="Conversion.Expansions"/>)。</summary>
    internal static Conversion Expand(CompositionEnv env, Conversion conversion, ChosenClause chosen, IReadOnlyList<string>? engineCandidates = null)
    {
        // 1 つのまとまりの文節 (ユーティリティ変換の Replace・書き換えた文節) は候補を足さないので、変換エンジンの一覧も頼まない (候補の一覧は Built のまま)
        if (chosen.Clause.IsUnit) return conversion;
        // 案の文節は、文節が 1 つの案のその文節の一覧を先に開いて、その候補を足す
        if (chosen.Clause is Clause.Whole { Alternatives: var alternatives })
        {
            foreach (var only in alternatives.Values.Where(c => c.Count == 1).Select(c => c[0]).Where(c => !conversion.Expansions.ContainsKey(c)))
                conversion = Expand(env, conversion, new ChosenClause(only, ClauseEdit.None, conversion.Expansions));
            chosen = chosen with { Expansions = conversion.Expansions };
        }
        List<string> candidates = [.. Expanded(env, chosen, engineCandidates)];
        // 入力中の候補 (BuildTypingConversion が engineCandidates を渡す) は打つたびに作り、変換エンジンに頼まないので、短い候補を追加しない
        var lengths = engineCandidates is null ? AddShorter(env, chosen.Clause, candidates) : ImmutableDictionary<string, int>.Empty;
        return conversion with { Expansions = conversion.Expansions.SetItem(chosen.Clause, new ClauseExpansion(candidates, lengths)) };
    }

    /// <summary>
    /// 読みの先頭の一部のみを変換した候補を、読みの長いものから candidates の最後に追加し (下に行くほど文節が短くなる)、その読みの文字数を返す。
    /// 案の文節 (<see cref="Clause.Whole"/>) には追加しない (選んでいる案の文節に分けてから縮める)。
    /// </summary>
    private static ImmutableDictionary<string, int> AddShorter(CompositionEnv env, Clause clause, List<string> candidates)
    {
        var lengths = ImmutableDictionary<string, int>.Empty;
        if (clause is not Clause.Japanese { Reading: { Length: >= 2 } reading } || env.Services.ShorterCandidates is not { } shorter) return lengths;
        // ClauseCandidates.DistinctShown と同じく、入力欄に見える文字が同じ候補は追加しない
        string Shown(string part, string text) => NotationRules.Write(ComposedText.Converted(part, text), env.Settings.Punctuation);
        var shown = candidates.Select(c => Shown(reading, c)).ToHashSet(StringComparer.Ordinal);
        foreach (var (text, length) in shorter(reading, env.Deadline))
        {
            if (length <= 0 || length >= reading.Length) continue;
            var part = reading[..length];
            var normalized = TextChars.NormalizeHalfWidth(text, part);
            // 見える文字は読みによって変わるので、同じ文字の候補も除く (Lengths のキーは候補の文字なので、読み全体の候補と同じ文字だと混ざる)
            if (normalized.Length == 0 || candidates.Contains(normalized) || !shown.Add(Shown(part, normalized))) continue;
            candidates.Add(normalized);
            lengths = lengths.Add(normalized, length);
        }
        return lengths;
    }

    /// <summary><see cref="Expand"/> の並び。足す一覧が無ければ今の並び (キーで選んだ一覧に無い形を含む) のまま。</summary>
    private static IReadOnlyList<string> Expanded(CompositionEnv env, ChosenClause chosen, IReadOnlyList<string>? engineCandidates) =>
        // 案の文節は、文節が 1 つの案のその文節の一覧を足す
        chosen.Clause is Clause.Whole whole ? ConversionStart.WithSingleClauseCandidates(whole, chosen.Candidates, chosen.Expansions)
        : ClauseCandidates.WithEngineCandidates(env, chosen.Clause, chosen.Candidates, engineCandidates);
}
