// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using Meltype.Conversion.Utility;
using Meltype.Detection;
using Meltype.Dictionary;
using Meltype.Conversion;
using Meltype.Learning;
using Meltype.Notation;
using System.Collections.Immutable;

namespace Meltype.Composition;

/// <summary>
/// 変換ボックスの処理が使う、入力欄の状態でないもの (判定器・変換エンジン・辞書・学習データ・入力欄のアプリの設定・OS の機能)。出来事ごとに作って渡す。
/// </summary>
internal sealed record CompositionEnv(CompositionDetector Detector, ConversionService Conversion, CompositionServices Services, Config.Settings Settings)
    : ConversionEnv(Detector, Conversion, Services, Settings)
{
    /// <summary>
    /// 確定したときの学習。打っている間の打鍵では使わないので、使うときに作る (1 打鍵ごとに作らない)。
    /// with で複製した env が古い値を使い回さないよう、持ち主と LogTypedText を確認する。
    /// </summary>
    public CompositionLearning Learning
    {
        get
        {
            var logTypedText = Settings.LogTypedText;
            if (_learning is { } cached && ReferenceEquals(cached.Owner, this) && cached.LogTypedText == logTypedText) return cached.Value;
            var built = new CompositionLearning(Services, logTypedText, Detector.ProperNouns, Detector.Engine.SurfaceCost);
            _learning = new(this, logTypedText, built);
            return built;
        }
    }

    private sealed record LearningMemo(CompositionEnv Owner, bool LogTypedText, CompositionLearning Value);

    private LearningMemo? _learning;

    /// <summary>キーの働き。設定を読み直したときに作ったものを渡す。渡さなければ、使うときに Settings から作る。</summary>
    public Keymap Keymap { get => field ??= Keymap.FromSettings(Settings); init; }

    /// <summary>フロントが入力中の文節の候補も出すか。</summary>
    public bool ShowTypingCandidates { get; init; }

    /// <summary>前の出来事までに出した表示 (隠したら null)。表示を作り直さない出来事は、この表示を返す。持つのはホスト (<see cref="Ime.ImeSessionState.ShownView"/>)。</summary>
    public CompositionView? Shown { get; init; }

    /// <summary>この出来事の出力。env を作り直す (<c>with</c>) と同じ出力を共有する。</summary>
    public EventOutput Output { get; init; } = new();

    /// <summary>入力を覚えないように求める入力欄か。その欄で扱った未確定入力は、欄を離れて確定しても学習しない (<see cref="CompositionInput.Private"/>)。</summary>
    public bool PrivateField { get; init; }

    /// <summary>Space・確定では、答えを後から受け取れるフロントでも変換エンジンの答えを待つ (待つ上限は変換エンジンが決める)。</summary>
    internal CompositionEnv WaitingForInput() => this with { WaitsForAnswers = true };

    /// <summary>
    /// ライブ変換の答えを待たず (<see cref="ConversionEnv.LiveDeadline"/>)、届いている答えのみで、ふつうは見えている表示を読む env。
    /// Mac は打つたびにライブ変換の答えを LiveDeadline まで待つ。F6〜F10・Esc の一段戻しの「見た目が変わるか」の比較や、
    /// F6〜F8 のかなの学習・確定のログに残す文節でも待つと、待つ間に届いた見えていない答えを使ってしまう。
    /// </summary>
    internal CompositionEnv WithoutLiveWait() => this with { LiveDeadline = new(canceled: true) };

    /// <summary>フロントが送ってきた、キャレットの前の確定済みの文字 (この出来事の前のもの。読めなければ null)。</summary>
    public string? Before { get; init; }

    /// <summary>フロントが送ってきた、キャレットの後ろの確定済みの文字 (読めなければ null)。</summary>
    public string? After { get; init; }

    /// <summary>入力欄で選んでいる文字 (変換キーで再変換する。フロントが送ってきたもの)。</summary>
    public string? Selection { get; init; }

    /// <summary>このキーで始める入力の、打ち始めの / を中黒 (・) にするか (<see cref="CompositionTextState.SlashAtStart"/>)。</summary>
    public bool SlashAtStart { get; init; }
}

internal enum ConversionTrigger { Other, Space, Tab }

/// <summary>
/// 自分の確定の記録。Shown は確定したときにフロントが渡したキャレットの前の文字 (読めなければ null)、Text は確定した後のキャレットの前の文字 (末尾の 20 文字まで)。
/// キャレットの前が読めないときと、確定がまだ入っていないときの文脈に使う (<see cref="CompositionContext.ContextOf"/>)。
/// </summary>
internal sealed record OwnCommit(string? Shown, string Text);

/// <summary>
/// 1 回の変換 (Space などで始めてから、確定するか取り消すまで) の値。書き換えず、操作のたびに新しい値を作る。
/// 文の案 (<see cref="Clauses"/>: 変換エンジンの答えから作った文節の並び) と、ユーザーの操作 (<see cref="Edits"/>) に分けて持つ。
/// 区切りを動かしたときは、変換し直した文節の並びを新しい文の案にする (並びを区切りの位置から毎回作り直すと、変換エンジンへの要求が増える)。
/// </summary>
/// <param name="StartedBy">
/// 変換を始めたキー。Tab なら変換中の Tab で候補を送る (issue #219)。
/// </param>
/// <param name="PreferJapanese">Shift+Space で、英語と判定した語もローマ字として読んで変換した。届いた答えで作り直すときも同じにする。</param>
internal sealed record Conversion(IReadOnlyList<Clause> Clauses, ConversionTrigger StartedBy, bool PreferJapanese, ConversionEdits Edits)
{
    public Conversion(IReadOnlyList<Clause> clauses, ConversionTrigger startedBy, bool preferJapanese, int selected = 0)
        : this(clauses, startedBy, preferJapanese, new ConversionEdits(selected, false, ImmutableDictionary<Clause, ClauseEdit>.Empty.WithComparers(ReferenceEqualityComparer.Instance))) { }

    /// <summary>
    /// 文節を選んだときに、変換エンジンの候補の一覧を文節の候補 (<see cref="Clause.Built"/>) に入れた並び (<see cref="CandidateChoice.ExpandSelected"/>)。
    /// 変換エンジンから届いた一覧なので、ユーザーの操作 (<see cref="Edits"/>) でなく変換の側に、文節の参照ごとに持つ。案の文節の、案の中の文節の一覧も入る。
    /// </summary>
    public ImmutableDictionary<Clause, ClauseExpansion> Expansions { get; init; } = ImmutableDictionary<Clause, ClauseExpansion>.Empty.WithComparers(ReferenceEqualityComparer.Instance);

    /// <summary>選んでいる文節の番号。</summary>
    public int Selected => Edits.Selected;

    /// <summary>index の文節に、ユーザーの操作を当てたもの。</summary>
    public ChosenClause Chosen(int index) => Chosen(Clauses[index]);

    /// <summary>clause に、ユーザーの操作と変換エンジンの一覧を当てたもの。</summary>
    public ChosenClause Chosen(Clause clause) => new(clause, Edits.Of(clause), Expansions);

    /// <summary>文節の並びに、ユーザーの操作を当てたもの。</summary>
    public IReadOnlyList<ChosenClause> ChosenClauses => [.. Clauses.Select(Chosen)];

    public ChosenClause SelectedClause => Chosen(Selected);

    /// <summary>候補の一覧を出した (CandidatesOnSecondSpace のとき、変換を始めたときは出さない)。</summary>
    public bool CandidatesShown { get; init; }

    public Conversion WithSelected(int selected) => this with { Edits = Edits with { Selected = selected } };

    /// <summary>clause の操作を edit にする。</summary>
    public Conversion WithEdit(Clause clause, ClauseEdit edit) => this with { Edits = Edits with { Clauses = Edits.Clauses.SetItem(clause, edit) } };

    /// <summary>文節の並びの old を replacement にし、old の操作と変換エンジンの一覧を replacement に付け替える。</summary>
    public Conversion Replace(Clause old, Clause replacement) => this with
    {
        Clauses = [.. Clauses.Select(c => ReferenceEquals(c, old) ? replacement : c)],
        Edits = Edits.Replace(old, replacement),
        Expansions = Expansions.TryGetValue(old, out var expansion) ? Expansions.Remove(old).SetItem(replacement, expansion) : Expansions,
    };
}

/// <summary>
/// 変換エンジンの一覧を入れた文節の候補の並び。Lengths は、Candidates のうち短い読みの候補 (ShorterCandidates) と、その読みの文字数 (読み全体の先頭から)。
/// Lengths にない候補は、読み全体の候補。
/// </summary>
internal sealed record ClauseExpansion(IReadOnlyList<string> Candidates, ImmutableDictionary<string, int> Lengths);

/// <summary>
/// 変換中のユーザーの操作。Clauses は文節ごとの選んだ候補 (文節は参照で見分ける。区切りを動かして変換し直した文節は新しい文節なので、操作は引き継がない)。
/// Resized は文節の区切りを動かしたか (届いた答えで作り直すと、ユーザーの操作が消える)。
/// </summary>
internal sealed record ConversionEdits(int Selected, bool Resized, ImmutableDictionary<Clause, ClauseEdit> Clauses)
{
    public ClauseEdit Of(Clause clause) => Clauses.TryGetValue(clause, out var edit) ? edit : ClauseEdit.None;

    /// <summary>old の操作を、old に代わる文節 replacement に付け替える (文節を書き換えずに中身を変えた新しい文節にしたとき)。</summary>
    public ConversionEdits Replace(Clause old, Clause replacement) =>
        Clauses.TryGetValue(old, out var edit) ? this with { Clauses = Clauses.Remove(old).SetItem(replacement, edit) } : this;
}

/// <summary>
/// 文節 1 つの操作。Choice は選んでいる候補 (null なら最初の候補)、Changed は候補を選び直したか (確定時に学習する)、
/// Added は一覧に無い形をキーで選んだもの (文節だけの F6〜F10・Esc のかな。一覧の最後に並べ、選び直しても消さない: ↑↓ で戻れる)。
/// </summary>
internal sealed record ClauseEdit(string? Choice, bool Changed, ImmutableList<string> Added)
{
    public static readonly ClauseEdit None = new(null, false, []);
}

/// <summary>
/// 文節と、その文節のユーザーの操作。候補の一覧・選んでいる候補は、ここから作る。
/// Expansions は変換の変換エンジンの一覧 (<see cref="Conversion.Expansions"/>)。変換の外の文節 (作っている途中) は null。
/// </summary>
internal readonly record struct ChosenClause(Clause Clause, ClauseEdit Edit, ImmutableDictionary<Clause, ClauseExpansion>? Expansions = null)
{
    /// <summary>文節を選んだときに入れた変換エンジンの一覧。まだ頼んでいなければ null。</summary>
    public IReadOnlyList<string>? Expansion => Expansions?.GetValueOrDefault(Clause)?.Candidates;

    /// <summary>候補の一覧のうち変換エンジンと文節を作るときに決まる分: <see cref="Expansion"/> (無ければ <see cref="Clause.Built"/>)。</summary>
    public IReadOnlyList<string> Listed => Expansion ?? Clause.Built;

    /// <summary>候補の一覧: <see cref="Listed"/> の後ろに、キーで選んだ一覧に無い形。</summary>
    public IReadOnlyList<string> Candidates
    {
        get
        {
            var listed = Listed;
            if (Edit.Added.Count == 0) return listed;
            var added = Edit.Added.Where(a => !listed.Contains(a)).ToList();
            return added.Count == 0 ? listed : [.. listed, .. added];
        }
    }

    public int Index
    {
        get
        {
            if (Edit.Choice is null) return 0;
            var candidates = Candidates;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates[i] == Edit.Choice) return i;
            }
            return -1;
        }
    }

    public string Text => Edit.Choice ?? Listed[0];

    /// <summary><see cref="Listed"/> のうち、読み全体の候補。</summary>
    public IEnumerable<string> FullLength => Lengths is { } lengths ? Listed.Where(c => !lengths.ContainsKey(c)) : Listed;

    /// <summary>候補 text の読みの文字数。短い読みの候補 (<see cref="ClauseExpansion.Lengths"/>) でなければ、縮める前の読み全体。Added は、短い候補と同じ文字でも読み全体のもの。</summary>
    public int LengthOf(string text) =>
        !Edit.Added.Contains(text) && Lengths?.TryGetValue(text, out var length) == true ? length : (Clause.ShrunkFrom?.Whole ?? Clause).Reading.Length;

    private ImmutableDictionary<string, int>? Lengths => Expansions?.GetValueOrDefault(Clause)?.Lengths;

    /// <summary>文節の並びの、選んでいる候補の文字 (<see cref="ClauseText.Candidate"/>)。</summary>
    public static ComposedText Composed(IEnumerable<ChosenClause> clauses) => ComposedText.Concat(clauses.Select(c => ClauseText.Candidate(c.Clause, c.Text)));

    public bool Changed => Edit.Changed;

    public string Reading => Clause.Reading;

    public bool IsEnglish => Clause.IsEnglish;

    public string? Raw => Clause.Raw;

    public string? Kana => Clause.Kana;

    public string? Engine => Clause.Engine;

    public string? ZenzaiText => Clause.ZenzaiText;

    public IReadOnlyList<string?>? Colors => Clause.Colors;

    public ImmutableHashSet<string> NotLearned => Clause.NotLearned;

    public ImmutableHashSet<string> Translations => Clause.Translations;

    public ImmutableList<(string Text, IReadOnlyList<UtilityFormat> Formats)> UtilityRankingKeys => Clause.UtilityRankingKeys;
}

/// <summary>打ちかけの読み・英字の続きの予測の候補。Key は作ったときの打ちかけ。Index は Tab で選んでいるもの (-1 なら選んでいない)。</summary>
internal sealed record PredictionList(string Key, List<Prediction> Items)
{
    public int Index { get; init; } = -1;
}

/// <summary>
/// 入力欄 1 つ分の変換ボックスの状態 (データだけ)。出来事の入口は <see cref="CompositionController"/>、
/// 場面を移す・文脈を捨てるのは <see cref="CompositionLifecycle"/>。場面と一緒に終わる値は <see cref="Scene"/> に、ほかの値はここに置く。
/// </summary>
internal sealed class CompositionState
{
    /// <summary>今の場面。移すのは <see cref="CompositionLifecycle"/> だけ。</summary>
    public CompositionScene Scene = CompositionScene.Idle.Instance;

    /// <summary>英数 (直接入力) か。入力中なら、入力が終わったときに英数に戻るか (英数で再変換した・入力中に OS が IME を閉じた・ゲームに移った)。</summary>
    public bool Direct;

    /// <summary>直前の確定 (出来事をまたいで残す)。</summary>
    public OwnCommit? Last
    {
        get => _last;
        set
        {
            _last = value;
            ContextVersion++;
        }
    }

    /// <summary>F6〜F10 のあとに打った英字で確定しているところか (確定した英字は語の途中なので、英語の語として覚えない)。</summary>
    public bool WordContinues;

    /// <summary>
    /// <see cref="Last"/> を書いた回数。1 つの出来事の中で文脈 (<see cref="Conversion.TextContext"/>) を作り直すかの判定に使う。
    /// <see cref="Last"/> を書く所が数えるので、書き忘れが無い。
    /// </summary>
    public int ContextVersion { get; private set; }

    private OwnCommit? _last;
}
