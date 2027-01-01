// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using Meltype.Conversion;
using Meltype.Input;

namespace Meltype.Composition;

/// <summary>変換中のキー: 文節の移動・候補を選ぶ・区切りを動かす・文節までの確定・選んだ文節だけの F6〜F10 と Esc。</summary>
internal static class ConvertingKeys
{
    /// <summary>変換中の行のキーと、変換中の 1〜9。処理したら true。</summary>
    internal static bool Handle(CompositionState state, CompositionScene.Converting scene, CompositionEnv env, Chord chord)
    {
        var keymap = env.Keymap;
        if (keymap.Converting.TryGetValue(chord, out var action)) return Run(state, scene, env, action);
        // 候補の一覧の番号 (1〜9) で選ぶ。番号の無い候補 (一覧より後ろ) なら、普通に打った数字として扱う。
        var row = chord switch
        {
            { Modifiers: ShortcutModifiers.None, Vk: >= 0x31 and <= 0x39 } => chord.Vk - 0x31,
            { Modifiers: ShortcutModifiers.None, Vk: >= 0x61 and <= 0x69 } => chord.Vk - 0x61,
            _ => -1,
        };
        return row >= 0 && keymap.Digits is DigitsAction.SelectCandidate && SelectByNumber(state, scene, env, row);
    }

    private static bool Run(CompositionState state, CompositionScene.Converting scene, CompositionEnv env, ConvertingAction action)
    {
        var (input, conversion) = (scene.Input, scene.Conversion);
        bool Move(Conversion moved)
        {
            CompositionLifecycle.Update(state, scene, moved);
            return true;
        }
        return action switch
        {
            ConvertingAction.NextCandidate => Move(CandidateChoice.NextCandidate(input, conversion, env, +1)),
            ConvertingAction.PreviousCandidate => Move(CandidateChoice.NextCandidate(input, conversion, env, -1)),
            ConvertingAction.NextPage => Move(CandidateChoice.NextCandidatePage(input, conversion, env, +1)),
            ConvertingAction.PreviousPage => Move(CandidateChoice.NextCandidatePage(input, conversion, env, -1)),
            ConvertingAction.NextClause => Move(SelectClause(conversion, +1)),
            ConvertingAction.PreviousClause => Move(SelectClause(conversion, -1)),
            ConvertingAction.ExtendClause => Move(ClauseResize.Resize(input, conversion, env, +1)),
            ConvertingAction.ShrinkClause => Move(ClauseResize.Resize(input, conversion, env, -1)),
            ConvertingAction.Commit => CommitAndKeep(state, scene, env),
            ConvertingAction.CommitThroughClause commit => CommitThroughAndKeep(state, scene, env, commit.KeepConverting),
            ConvertingAction.ClauseForm form => ClauseOnly(conversion, form.Always) && FunctionKey(state, scene, env, form.Mode),
            ConvertingAction.ClauseHalfWidth form => ClauseOnly(conversion, form.Always) &&
                FunctionKey(state, scene, env, FormKeys.HalfWidthMode(conversion.SelectedClause.Text)),
            ConvertingAction.BackToTyping => StopAndKeep(state, input),
            ConvertingAction.RevertClauseToKana => RevertClauseToKana(state, scene, env),
            ConvertingAction.TabInConversion tab => TabKey(state, scene, env, tab.Step),
            _ => throw new InvalidOperationException(),
        };
    }

    private static bool CommitAndKeep(CompositionState state, CompositionScene.Converting scene, CompositionEnv env)
    {
        CompositionCommit.Commit(state, scene, env);
        return true;
    }

    private static bool CommitThroughAndKeep(CompositionState state, CompositionScene.Converting scene, CompositionEnv env, bool keepConverting)
    {
        CompositionCommit.ThroughSelectedClause(state, scene, env, keepConverting);
        return true;
    }

    private static bool StopAndKeep(CompositionState state, CompositionInput input)
    {
        CompositionLifecycle.StopConverting(state, input);
        return true;
    }

    /// <summary>案の文節は文節に分けてから、step 個先の文節を選ぶ (端では止まる)。</summary>
    private static Conversion SelectClause(Conversion conversion, int step)
    {
        // 案の文節から移るときのみ分ける (ほかの文節から移ってきて、案を選び直せるように)
        if (conversion.SelectedClause.Clause is Clause.Whole) conversion = ConversionStart.SplitAlternatives(conversion);
        // 縮めた文節から移るときは、その長さで決める (移らないときは決めない)
        var next = conversion.Selected + step;
        return next >= 0 && next < conversion.Clauses.Count ? ClauseResize.FixClauseLength(conversion).WithSelected(next) : conversion;
    }

    /// <summary>
    /// F6〜F10 などを、選んでいる文節のみに使うか。always でなければ、文節の区切りを動かした後 (<see cref="ConversionEdits.Resized"/>) と、短い候補で縮めている間のみ。
    /// 縮めている間は、読み全体の候補に戻れば元の区切りに戻るので、Resized にしていない (<see cref="ClauseResize.FixClauseLength"/> で決めたときに Resized にする)。
    /// </summary>
    private static bool ClauseOnly(Conversion conversion, bool always) =>
        conversion.Clauses.Count > 1 && (always || conversion.Edits.Resized || conversion.SelectedClause.Clause.ShrunkFrom is not null);

    /// <summary>選んでいる文節のみを mode の表示にする。書き換えた文節 (敬語) は、候補で元の文字に戻すか書き換えたまま確定するだけで、形を変えない。</summary>
    private static bool FunctionKey(CompositionState state, CompositionScene.Converting scene, CompositionEnv env, DisplayMode mode)
    {
        if (scene.Conversion.SelectedClause.Clause is not Clause.Rewritten && ApplyFunctionKeyToClause(scene.Input, scene.Conversion, env, mode) is { } applied) CompositionLifecycle.Update(state, scene, applied);
        return true;
    }

    private static bool TabKey(CompositionState state, CompositionScene.Converting scene, CompositionEnv env, int step)
    {
        var (input, conversion) = (scene.Input, scene.Conversion);
        if (CompositionSpelling.FindMisspelling(input, env) is { } typo)
        {
            // もしかして: 書き間違いを直して変換し直す。
            ConversionStart.StartConversion(state, CompositionSpelling.FixMisspelling(input, env, typo), env);
            return true;
        }
        if (conversion.StartedBy != ConversionTrigger.Tab) return false;
        // Tab で始めた変換の中では、Tab が次の候補、Shift+Tab が前の候補 (issue #219)。
        CompositionLifecycle.Update(state, scene, CandidateChoice.NextCandidate(input, conversion, env, step));
        return true;
    }

    private static bool RevertClauseToKana(CompositionState state, CompositionScene.Converting scene, CompositionEnv env)
    {
        var conversion = scene.Conversion;
        if (conversion.Clauses.Count > 1)
        {
            // 書き換えた文節 (敬語) は、かなに戻さない
            if (conversion.SelectedClause.Clause is Clause.Rewritten) return true;
            // 選んでいる文節だけをひらがなにして、変換は続ける (issue #670)
            if (conversion.SelectedClause is { IsEnglish: false } clause && clause.Text != clause.Reading)
            {
                CompositionLifecycle.Update(state, scene, ChooseForm(scene.Input, conversion, env, clause.Reading));
                return true;
            }
        }
        CompositionLifecycle.StopConverting(state, scene.Input);
        return true;
    }

    /// <summary>
    /// 数字キーで、今見えている候補の一覧のページから選ぶ (2 → そのページの 2 番目)。選んだら次の文節へ進み、
    /// 最後の文節なら確定する (Microsoft IME と同じく、番号で選んだ候補はそのまま使う)。
    /// </summary>
    private static bool SelectByNumber(CompositionState state, CompositionScene.Converting scene, CompositionEnv env, int row)
    {
        // 候補の一覧をまだ出していなければ、見えない候補を選ばずに普通に打った数字として扱う (CandidatesOnSecondSpace)。
        if (!CandidateChoice.CandidatesVisible(scene.Conversion, env)) return false;
        var conversion = CandidateChoice.ExpandSelected(scene.Conversion, env);
        var clause = conversion.SelectedClause;
        var candidates = clause.Candidates;
        var index = Math.Max(0, clause.Index) / CandidateChoice.CandidatePageSize * CandidateChoice.CandidatePageSize + row;
        if (index >= candidates.Count)
        {
            CompositionLifecycle.Update(state, scene, conversion);
            return false;
        }
        // 短い読みの候補なら文節を縮め、残りの読みの文節に進む
        conversion = ClauseResize.FixClauseLength(CandidateChoice.Choose(scene.Input, conversion, env, candidates[index]));
        if (conversion.Selected + 1 < conversion.Clauses.Count) CompositionLifecycle.Update(state, scene, conversion.WithSelected(conversion.Selected + 1));
        else CompositionCommit.Commit(state, CompositionLifecycle.Update(state, scene, conversion), env);
        return true;
    }

    /// <summary>変換前に矢印キーを押したとき: 文節に区切って、← なら最後の文節、→ なら最初の文節、↑ ↓ なら変換を始めたときの文節を選ぶ。</summary>
    internal static void EnterClauseSelection(CompositionState state, CompositionInput input, CompositionEnv env, int vk, bool shift)
    {
        if (ConversionStart.StartConversion(state, input, env) is not { } scene) return;
        // 変換前の矢印キーは文節を選ぶ操作なので、案の文節もすべて文節に分ける (案の文節に入ると、↑ ↓ ・Space で文節の候補ではなく案の文を選ぶことになる)
        var conversion = ConversionStart.SplitAlternatives(scene.Conversion);
        conversion = conversion.WithSelected(vk switch
        {
            VirtualKeys.Left => conversion.Clauses.Count - 1,
            VirtualKeys.Right => 0,
            _ => Sentences.InitialClause(env, conversion.Clauses),
        });
        if (shift && vk is VirtualKeys.Left or VirtualKeys.Right) conversion = ClauseResize.Resize(input, conversion, env, vk == VirtualKeys.Left ? -1 : +1);
        else if (vk == VirtualKeys.Up) conversion = CandidateChoice.NextCandidate(scene.Input, conversion, env, -1);
        CompositionLifecycle.Update(state, scene, conversion);
    }

    /// <summary>
    /// 選んでいる文節で、キーで決めた形 text (文節だけの F6〜F10・Esc のかな) を選ぶ。一覧に無い形は、一覧の最後に並べる (<see cref="ClauseEdit.Added"/>)。
    /// 候補から選んだのと同じく、確定したら学習し、打った対になる記号の文節なら対の相手を合わせる (<see cref="CandidateChoice.MatchPairedSymbols"/>)。
    /// 縮めた文節は、その長さで決めてから選ぶ。
    /// </summary>
    private static Conversion ChooseForm(CompositionInput input, Conversion conversion, CompositionEnv env, string text)
    {
        conversion = ClauseResize.FixClauseLength(conversion);
        var clause = conversion.SelectedClause;
        // 短い読みの候補と同じ文字でも、読み全体の候補として Added に入れる (入れないと短い候補を選んだことになる)
        var added = clause.Candidates.Contains(text) && clause.LengthOf(text) == clause.Reading.Length ? clause.Edit.Added : clause.Edit.Added.Add(text);
        conversion = conversion.WithEdit(clause.Clause, clause.Edit with { Choice = text, Changed = true, Added = added });
        return EngineClauses.IsPairedSymbol(clause.Clause) ? CandidateChoice.MatchPairedSymbols(input, conversion, env) : conversion;
    }

    /// <summary>
    /// 選んでいる文節だけを、ひらがな / カタカナ / 半角カタカナ / 全角英数 / 半角英数にする。
    /// 打った英字や読みが分からない文節 (<see cref="ClauseCandidates.Form"/> が null) では、文全体に効かせずに何もしない (null)。issue #678
    /// </summary>
    private static Conversion? ApplyFunctionKeyToClause(CompositionInput input, Conversion conversion, CompositionEnv env, DisplayMode mode) =>
        ClauseCandidates.Form(conversion.SelectedClause.Clause, mode) is { } text ? ChooseForm(input, conversion, env, text) : null;
}
