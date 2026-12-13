// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using Meltype.Conversion;
using Meltype.Conversion.Engines;
using Meltype.Detection;
using Meltype.Dictionary;
using Meltype.Learning;

namespace Meltype.Composition;

/// <summary>
/// CompositionController が使う辞書・学習データと、設定でない外の入力。文節を作る処理が使うものは <see cref="ConversionSources"/> に置く。
/// 設定は <see cref="Config.Settings"/> を別に渡す。
/// </summary>
internal sealed record CompositionServices : ConversionSources
{
    /// <summary>
    /// 読みの先頭の一部のみを変換した候補 (わたしは → 私・渡し・輪) と、その読みの文字数 (読み, 答えを待ってよい時刻)。読みの長い順 (なければ null)。
    /// 文節の候補の一覧で全体の候補の後ろに出し、選ぶと文節をその長さに縮めて、残りの読みを次の文節にする (macOS 標準の日本語入力と同じ)。
    /// </summary>
    public Func<string, Deadline, IReadOnlyList<(string Text, int Length)>>? ShorterCandidates { get; init; }

    /// <summary>候補の日本語の意味 (ウィクショナリー)。null なら英訳だけ。</summary>
    public MeaningDictionary? Meanings { get; init; }

    /// <summary>よくある書き間違い (ブレスレッド → ブレスレット) の辞書。「もしかして」に使う。null なら出さない。</summary>
    public MisspellingDictionary? Misspellings { get; init; }

    /// <summary>よく使う語の読み・付属語・活用した形 (英語で確定した語を後ろの日本語に合わせてかなに直すときの、読みが語かの判定と、学習のよく使う日本語の判定)。null なら使わない。</summary>
    public JapaneseLexicon? Lexicon { get; init; }

    /// <summary>
    /// macOS 標準の日本語入力と同じく、変換を始めた Space (1 回目) では文全体を文節に区切って変換し、候補の一覧は出さないか。
    /// 2 回目の Space (↓・↑・Shift+Space・PageDown なども) で、選んでいる文節を次の候補にして一覧を出す。一覧を出すまでは数字キーで候補を選ばない。
    /// 設定ではなく、フロント (Mac 版) が決める。
    /// </summary>
    public Func<bool> CandidatesOnSecondSpace { get; init; } = () => false;

    /// <summary>
    /// ライブ変換で、変換エンジンの答えを 1 回の入力で待つ上限 (ms)。Space などで待つ時間 (InputBudgetMs) 以下にする。
    /// 0 (デフォルト) なら待たず、答えの届いていない読みはかなで出して、答えが届いたら差し替える。待つと、打つたびに かな → 漢字 と切り替わってちらつかない (Mac 版)。
    /// </summary>
    public int LiveConversionWaitMs { get; init; }

    /// <summary>入力欄ごとの入力モードの学習。null なら覚えない。</summary>
    public FieldModes? FieldModes { get; init; }

    /// <summary>予測変換の候補を出す元 (null なら出さない)。</summary>
    public Predictor? Predictor { get; init; }

    /// <summary>学習データを除いたもの (設定 Settings.LearningEnabled が OFF のとき)。学習データを足したら、ここでも除く。</summary>
    public CompositionServices WithoutLearning() => this with { History = null, TranslationHistory = null, UtilityFormats = null, Languages = null, FieldModes = null, Predictor = Predictor?.WithoutLearning() };
}
