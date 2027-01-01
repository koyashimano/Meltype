// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

using System.Collections.Immutable;
using System.Collections.Frozen;

namespace Meltype.Notation;

/// <summary>
/// 日本語の区間に打った記号 (<see cref="SpanKind.Symbol"/> の区間) の形を決める。記号 1 つずつの形は <see cref="SymbolForms.Japanese"/>。
/// / は、かな・漢字のすぐ後ろだけ日本語の中の形にする (いろん/ますく → いろん・ますく: issue #502)。英字・数字の後ろ (and/or、3/4、URL) と入力の始め (/help) は / のまま (issue #122)。
/// 対になる記号 ([ ] ( ) { } ' ") は並び全体で幅を決める。設定「記号の形」で形を決めた ( ) { } " ' は、開きの直前が半角の文字 (printf(x)・hello (world)) なら半角、そうでなければ中が英語でも設定の記号にし、閉じを開きにそろえる (<see cref="HalfWidthBefore"/>)。ここから下は、Meltype が決める記号の規則。
/// 開きと閉じの記号は同じ幅にする。すぐ後ろが英語 ((Ooh) か、開きか閉じの記号の片方が半角 ("…Go Through!"・printf("にほんご")) なら、両方を半角にする。
/// 閉じの記号が英語の語のすぐ後ろ (間の記号 ! . は飛ばす: …Through!") なら、閉じも、間の記号も半角にする。
/// まだ閉じていない開きの記号の後ろに英語の語がある ("打ち上げ話はGo) も、英語の文を続けて打っているので半角にする。
/// </summary>
internal static class TypedSymbols
{
    /// <summary>c が、幅をこの規則で決める打った記号か。</summary>
    public static bool Is(char c) => c is '[' or ']' or '(' or ')' or '{' or '}' or '\'' or '"';

    /// <summary>開きの記号と、その閉じの記号 ([ ] は日本語の入力では「」なので、英語の前後でも半角にしない)。</summary>
    private static readonly FrozenDictionary<char, char> Openers = new Dictionary<char, char>() { ['('] = ')', ['{'] = '}', ['"'] = '"', ['\''] = '\'' }.ToFrozenDictionary();

    /// <summary>組にする記号 (幅をそろえないが、変換で選び直すときに対の相手を同じ形にする [ ] も含める)。</summary>
    private static readonly FrozenDictionary<char, char> AllOpeners = new Dictionary<char, char>(Openers) { ['['] = ']' }.ToFrozenDictionary();

    /// <summary>
    /// typed は打った文字。openQuotes は入力の前で開いたままの引用符と括弧 (と、その前の文字が半角か)。
    /// 組の片方が決まった形 (英語の区間の半角・変換で選び直した ＂ “ など) なら、もう片方の打った記号も同じ形にする。
    /// </summary>
    public static ComposedText Apply(ComposedText text, string typed, SymbolStyle style, OpenQuotes openQuotes)
    {
        var typedSpans = text.Spans;
        var hasSymbol = false;
        for (var i = 0; i < typedSpans.Count; i++)
        {
            if (typedSpans[i].Kind != SpanKind.Symbol) continue;
            hasSymbol = true;
            break;
        }
        if (!hasSymbol) return text;
        var chars = new List<(char C, SpanKind Kind)>();
        // 文字ごとの打った記号 (打った記号の文字と、その文節で選び直した文字。ほかは文字から読み替える: TypedOf)
        var typedSymbols = new List<char>();
        for (var i = 0; i < typedSpans.Count; i++)
        {
            var span = typedSpans[i];
            foreach (var c in span.Text)
            {
                chars.Add((c, span.Kind));
                // 組になる文字のない記号 (″) を選んだら、打った記号の組にしない (相手は選び直す前の文字のまま: 英語のそばの " は半角)
                typedSymbols.Add(span.Kind == SpanKind.Symbol ? c : span.Typed != '\0' && Partner(c, close: true) is not null ? span.Typed : TypedOf(c));
            }
        }
        var forms = new char?[chars.Count];
        var half = new bool[chars.Count];
        var marks = Marks(chars, typedSymbols);
        var closing = Closing(marks, openQuotes);
        if (typed.Length > 0) Decide(chars, marks, closing, forms, half, style, openQuotes);
        // 1 文字ずつ区間にするので、隣り合う同じ種類の区間はその場でつなぐ (作ってからまとめ直さない)
        var spans = new List<TextSpan>(chars.Count);
        for (var i = 0; i < chars.Count; i++)
        {
            var (c, kind) = chars[i];
            var (spanKind, shown) = kind switch
            {
                SpanKind.Symbol when forms[i] is { } form => (form < 0x80 ? SpanKind.English : SpanKind.Japanese, form.ToString()),
                SpanKind.Symbol when half[i] || c == '/' && !(i > 0 && chars[i - 1] is { Kind: SpanKind.Japanese, C: >= '\u3000' }) => (SpanKind.English, c.ToString()),
                SpanKind.Symbol => (SpanKind.Japanese, SymbolForms.Japanese(c, style, closing[i]).ToString()),
                // 半角にした記号の間の句読点 ("Go Through, ok") は、打った , . のまま。ほかの記号 (Go！) も打った半角にする
                SpanKind.Punctuation when half[i] => (SpanKind.English, c == '、' ? "," : "."),
                SpanKind.Japanese when half[i] => (SpanKind.English, ((char)(c - 0xFEE0)).ToString()),
                _ => (kind, c.ToString()),
            };
            if (spans.Count > 0 && spans[^1].Kind == spanKind && spanKind is SpanKind.Japanese or SpanKind.English)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + shown };
            else spans.Add(new(spanKind, shown));
        }
        return ComposedText.OfSpans(spans);
    }

    /// <summary>
    /// 文字ごとの打った記号 (記号でなければ \0)。typedSymbols は Apply が文字ごとに読み替えた打った記号。
    /// 英字に挟まれた ' (it's・don't) はアポストロフィなので記号にしない (引用符の組に数えない)。
    /// </summary>
    private static List<char> Marks(List<(char C, SpanKind Kind)> chars, List<char> typedSymbols) =>
        chars.Select((c, i) => c.C == '\'' && i > 0 && i < chars.Count - 1 && char.IsAsciiLetter(chars[i - 1].C) && char.IsAsciiLetter(chars[i + 1].C) ? '\0'
            : typedSymbols[i]).ToList();

    /// <summary>
    /// 文字ごとの、引用符を閉じる位置か。同じ引用符は開きと閉じを交互にする (<see cref="Pairs"/> と同じ組)。入力の前で開いたままの引用符は、最初を閉じにする。
    /// </summary>
    private static bool[] Closing(List<char> marks, OpenQuotes openQuotes)
    {
        var closing = new bool[marks.Count];
        foreach (var quote in (ReadOnlySpan<char>)['"', '\''])
        {
            var close = openQuotes.Has(quote);
            for (var i = 0; i < marks.Count; i++)
            {
                if (marks[i] != quote) continue;
                closing[i] = close;
                close = !close;
            }
        }
        return closing;
    }

    private static void Decide(List<(char C, SpanKind Kind)> chars, List<char> typed, bool[] closing, char?[] forms, bool[] half, SymbolStyle style, OpenQuotes openQuotes)
    {
        foreach (var (open, close) in Pairs(typed, openQuotes))
        {
            // 入力の前で開いたままの開きの閉じは、書かれた開きと同じ幅にする
            if (open < 0)
            {
                FitFixed(chars, half, close, openQuotes.Written(Opener(typed[close])) < 0x80);
                continue;
            }
            if (MatchPartner(chars, forms, open, close)) continue;
            if (chars[open].Kind != SpanKind.Symbol && (close < 0 || chars[close].Kind != SpanKind.Symbol)) continue;
            if (HalfWidthLink(chars, typed, half, open, close)) continue;
            // [ ] は日本語の入力では「」なので、英語の前後でも半角にしない
            if (!Openers.ContainsKey(typed[open])) continue;
            if (style.IsFixed(typed[open]))
            {
                var halfWidth = HalfWidthBefore(chars, forms, half, closing, style, openQuotes, open);
                FitFixed(chars, half, open, halfWidth);
                if (close >= 0) FitFixed(chars, half, close, halfWidth);
                continue;
            }
            DecideWidth(chars, half, style, open, close);
        }
        // 設定「記号の形」で形を決めた記号も、語の頭の英語の前なら半角にする (!git・*excel は全角だと記法にならない)
        HalfWidthWordPrefixes(chars, half);
    }

    /// <summary>
    /// Wiki リンクと Markdown の画像の記号なら、半角にして true。
    /// Wiki リンク (Obsidian の補完は [[ で始まる) は二重の開きだけでも、Markdown の画像は ![ 〜 ]( で半角にする。
    /// ! の無い [本文]( は半角にしない: 作品名の後ろに括弧で補足を書く日本語の文 (「タイトル」(2024)) と同じ打ち方になる。
    /// </summary>
    private static bool HalfWidthLink(List<(char C, SpanKind Kind)> chars, List<char> typed, bool[] half, int open, int close)
    {
        var wiki = open > 0 && typed[open - 1] == '[' || open + 1 < typed.Count && typed[open + 1] == '[';
        var image = open > 0 && chars[open - 1] is ('!', SpanKind.Symbol) && close >= 0 && close + 1 < typed.Count && typed[close + 1] == '(';
        var link = typed[open] == '[' && (wiki || image);
        if (!link && !(typed[open] == '(' && open > 0 && typed[open - 1] == ']' && half[open - 1])) return false;
        half[open] = true;
        if (close >= 0) half[close] = true;
        if (link && image) half[open - 1] = true;
        return true;
    }

    /// <summary>
    /// 設定「記号の形」で形を決めた開きの記号 open の直前 (空白は飛ばす) が半角の文字か。入力の始めなら、キャレットの前の文字 (openQuotes) で決める。
    /// 英字・数字・半角の記号の後ろはコードか英語 (printf(x)・hello (world)) なので半角、かな・漢字・全角の記号の後ろと何もない所は設定の記号にする。
    /// 前の記号は、先に決めた幅で見る (“a”“b” の 2 つ目の開きは、全角にした ” の後ろ)。
    /// </summary>
    private static bool HalfWidthBefore(List<(char C, SpanKind Kind)> chars, char?[] forms, bool[] half, bool[] closing, SymbolStyle style, OpenQuotes openQuotes, int open)
    {
        var k = open - 1;
        while (k >= 0 && char.IsWhiteSpace(chars[k].C)) k--;
        if (k < 0) return openQuotes.HalfWidthBefore;
        if (chars[k].Kind != SpanKind.Symbol) return chars[k].C < 0x80;
        return half[k] || (forms[k] ?? SymbolForms.Japanese(chars[k].C, style, closing[k])) < 0x80;
    }

    /// <summary>
    /// 設定「記号の形」で形を決めた記号 i を、halfWidth なら半角にする (そうでなければ設定の記号のまま)。
    /// 変えるのは打った記号 (Symbol) のみ (変換の候補の 「 や選び直した文字は、そのまま。閉じの記号 1 文字は、英単語のすぐ後ろでも区間分けが打った記号にする)。
    /// </summary>
    private static void FitFixed(List<(char C, SpanKind Kind)> chars, bool[] half, int i, bool halfWidth)
    {
        if (halfWidth && chars[i].Kind == SpanKind.Symbol) half[i] = true;
    }

    /// <summary>
    /// 語の頭 (入力の始めか空白の後ろ) に打った * + ! は、続けて打った同じ記号ごと、すぐ後ろが英語なら半角にする
    /// (検索の *excel・+excel: issue #2224。シェルのコマンドを実行する Claude Code・Jupyter の !git)。
    /// </summary>
    private static void HalfWidthWordPrefixes(List<(char C, SpanKind Kind)> chars, bool[] half)
    {
        for (var i = 0; i < chars.Count; i++)
        {
            if (chars[i] is not { Kind: SpanKind.Symbol, C: '*' or '+' or '!' } || i > 0 && chars[i - 1].C != ' ') continue;
            var next = i + 1;
            while (next < chars.Count && chars[next] == chars[i]) next++;
            if (next < chars.Count && chars[next].Kind is SpanKind.English or SpanKind.Protected && char.IsAsciiLetter(chars[next].C))
                Array.Fill(half, true, i, next - i);
            i = next - 1;
        }
    }

    /// <summary>
    /// 打った記号でない方 (選び直した形・変換エンジンの答えの 「) が日本語の形なら、打った記号の方をその形に合わせて true。
    /// 英語の区間の半角の記号は、幅の決まり (<see cref="DecideWidth"/>) で合わせる。
    /// </summary>
    private static bool MatchPartner(List<(char C, SpanKind Kind)> chars, char?[] forms, int open, int close)
    {
        if (close < 0 || (chars[open].Kind == SpanKind.Symbol) == (chars[close].Kind == SpanKind.Symbol)) return false;
        var (symbol, other) = chars[open].Kind == SpanKind.Symbol ? (open, close) : (close, open);
        if (chars[other].Kind != SpanKind.Japanese) return false;
        forms[symbol] = Partner(chars[other].C, symbol == close);
        return true;
    }

    /// <summary>
    /// 開きと閉じは同じ幅にする (片方が英語の区間の半角なら、もう片方も半角: printf("にほんご")・{a{にほん}b})。
    /// 中が空の組のすぐ後ろが英語 (''Go) も、英語を囲む記号として半角にする。
    /// </summary>
    private static void DecideWidth(List<(char C, SpanKind Kind)> chars, bool[] half, SymbolStyle style, int open, int close)
    {
        var afterEnglish = EnglishBeforeClose(chars, open, close);
        var unclosedBeforeEnglish = close < 0 && Enumerable.Range(open + 1, chars.Count - open - 1).Any(i => IsEnglishLetter(chars, i));
        var emptyBeforeEnglish = close == open + 1 && IsEnglishLetter(chars, close + 1);
        if (!IsHalf(chars, style, open) && !IsEnglishLetter(chars, open + 1) && !(close >= 0 && IsHalf(chars, style, close)) && afterEnglish < 0 && !unclosedBeforeEnglish && !emptyBeforeEnglish) return;
        half[open] = true;
        if (close >= 0) half[close] = true;
        for (var k = afterEnglish + 1; afterEnglish >= 0 && k < close; k++) half[k] = chars[k].Kind != SpanKind.Japanese || chars[k].C is >= '！' and <= '～';
    }

    /// <summary>閉じの記号の前の、間の記号 (Go! の ！) を飛ばした所が英字なら、その位置。無ければ -1。</summary>
    private static int EnglishBeforeClose(List<(char C, SpanKind Kind)> chars, int open, int close)
    {
        if (close <= open) return -1;
        var k = close - 1;
        while (k > open && IsTypedSymbol(chars, k)) k--;
        return k > open && IsEnglishLetter(chars, k) ? k : -1;
    }

    private static bool IsEnglishLetter(List<(char C, SpanKind Kind)> chars, int i) =>
        i >= 0 && i < chars.Count && chars[i].Kind is SpanKind.English or SpanKind.Protected && char.IsAsciiLetter(chars[i].C);

    // すでに半角の記号 (英語の区間の記号・日本語の中でも半角の ( ))
    private static bool IsHalf(List<(char C, SpanKind Kind)> chars, SymbolStyle style, int i) =>
        chars[i].Kind == SpanKind.Symbol ? SymbolForms.Japanese(chars[i].C, style, closing: false) == chars[i].C : chars[i].C < 0x80;

    // 間の記号。日本語の中で打った記号 (Go! の ！) は全角で、句読点は 、。 になっている
    private static bool IsTypedSymbol(List<(char C, SpanKind Kind)> chars, int i) =>
        chars[i].Kind == SpanKind.Punctuation || chars[i].C is >= '!' and <= '~' or >= '！' and <= '～' && !char.IsLetterOrDigit(chars[i].C);

    /// <summary>
    /// 開きの記号と、対になる閉じの記号の位置 (閉じていなければ -1)。typed は文字ごとの打った記号 (記号でなければ \0)。
    /// 入力の前で開いたままの開き (openQuotes) の、入力の中の閉じは、開きの位置を -1 にして返す。
    /// 括弧は入れ子を数え ({a{にほん}b} の外側の { は外側の })、引用符 (開きと閉じが同じ記号) は次の同じ記号と組にする。
    /// </summary>
    private static IEnumerable<(int Open, int Close)> Pairs(List<char> typed, OpenQuotes openQuotes)
    {
        var used = new bool[typed.Count];
        // 入力の前で開いたままの開き (openQuotes) は、入力の中の最初の閉じと組にする (開きの位置は -1)
        foreach (var (opener, closer) in AllOpeners)
        {
            if (!openQuotes.Has(opener)) continue;
            for (int k = 0, depth = 0; k < typed.Count; k++)
            {
                if (closer != opener && typed[k] == opener) depth++;
                else if (typed[k] == closer && depth-- == 0)
                {
                    used[k] = true;
                    yield return (-1, k);
                    break;
                }
            }
        }
        for (var i = 0; i < typed.Count; i++)
        {
            if (used[i] || !AllOpeners.TryGetValue(typed[i], out var closer)) continue;
            var close = -1;
            for (int k = i + 1, depth = 0; k < typed.Count; k++)
            {
                if (closer != typed[i] && typed[k] == typed[i]) depth++;
                else if (typed[k] == closer && depth-- == 0)
                {
                    close = k;
                    break;
                }
            }
            if (close >= 0) used[close] = true;
            yield return (i, close);
        }
    }

    /// <summary>形の決まった文字 c を打った記号に読み替えたもの (”・＂・「 → " [)。日本語の中の ￥ は打った \ (エスケープ)。記号でなければ \0。</summary>
    private static char TypedOf(char c) => c switch
    {
        _ when Is(c) => c,
        >= '！' and <= '～' when Is((char)(c - 0xFEE0)) => (char)(c - 0xFEE0),
        '￥' => '\\',
        _ => JapanesePairs.FirstOrDefault(p => p.Open == c || p.Close == c).Typed,
    };

    /// <summary>
    /// 日本語の中の記号の、開きと閉じの組と、その組の打った記号。
    /// 打った記号が \0 の組は、変換エンジンが打った記号の文節 ([ ( " ') の候補に出す括弧と引用符 (「 の文節の 『 【 〈)。選び直した文字の相手を決めるためにのみ使う。
    /// TypedOf で打った記号に読み替えると、z[ で打った 『 や変換エンジンの答えの中の 『 も打った ] と組になり、選び直していない入力の表記も変わるため。
    /// 括弧の組は Conversion の BracketCandidates (括弧のみの入力の候補) にもある。Notation からは参照できないので、別に持つ。
    /// </summary>
    private static readonly ImmutableArray<(char Open, char Close, char Typed)> JapanesePairs =
    [
        ('「', '」', '['), ('｢', '｣', '['), ('［', '］', '['), ('（', '）', '('), ('｛', '｝', '{'), ('”', '”', '"'), ('“', '”', '"'), ('〝', '〟', '"'), ('’', '’', '\''), ('‘', '’', '\''),
        ('『', '』', '\0'), ('【', '】', '\0'), ('〔', '〕', '\0'), ('〈', '〉', '\0'), ('《', '》', '\0'), ('〚', '〛', '\0'), ('〘', '〙', '\0'),
        ('«', '»', '\0'), ('‹', '›', '\0'), ('⁽', '⁾', '\0'), ('₍', '₎', '\0'), ('❝', '❞', '\0'), ('❛', '❜', '\0'),
    ];

    /// <summary>組の片方の形 c に合わせた、もう片方の形 (close なら閉じの形)。合わせる形が無ければ null (打った記号の既定の形にする)。</summary>
    private static char? Partner(char c, bool close)
    {
        if (Is(c)) return close ? Closer(c) : Opener(c);
        if (c is >= '！' and <= '～') return TypedOf(c) is var t && t != '\0' ? (char)((close ? Closer(t) : Opener(t)) + 0xFEE0) : null;
        foreach (var (open, closeChar, _) in JapanesePairs)
            if (c == open || c == closeChar) return close ? closeChar : open;
        return null;
    }

    private static char Closer(char c) => AllOpeners.TryGetValue(c, out var closer) ? closer : c;

    private static char Opener(char c) => AllOpeners.FirstOrDefault(p => p.Value == c, new(c, c)).Key;
}
