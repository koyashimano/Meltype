// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Meltype Contributors

namespace Meltype.Notation;

/// <summary>
/// 入力を始めたときの、キャレットの前の行の引用符と括弧。設定「記号の形」で形を決めた記号のみを数える。
/// Double・Single・Paren・Brace は、閉じていない " ' ( { の書かれた開きの文字 (なければ \0)。入力の中の最初の閉じを、その開きと組にする。
/// 引用符は、開きと閉じの形が違う引用符 (“” ‘’ 〝〟) の開きのみを数える (半角の " ' は、アポストロフィ・インチと区別できない)。
/// 括弧は、半角と設定で選んだ記号のどちらも数える (英文は空白で確定するので、Run the command (it is fast) の閉じは前の入力の開きと組にする)。
/// HalfWidthBefore は、空白を除いた最後の文字が半角か (入力の始めの開きの幅を決める)。
/// </summary>
internal readonly record struct OpenQuotes(char Double, char Single, char Paren, char Brace, bool HalfWidthBefore)
{
    public static OpenQuotes None => default;

    /// <summary>打った開きの記号 typed が、入力の前で開いたままなら書かれた開きの文字。開いていなければ \0。</summary>
    public char Written(char typed) => typed switch
    {
        '"' => Double,
        '\'' => Single,
        '(' => Paren,
        '{' => Brace,
        _ => '\0',
    };

    /// <summary>打った開きの記号 typed が、入力の前で開いたままか。</summary>
    public bool Has(char typed) => Written(typed) != '\0';

    /// <summary>キャレットの前の文字 precedingText (読めなければ null) の最後の行の、開いたままの引用符と括弧。</summary>
    public static OpenQuotes Before(string? precedingText, SymbolStyle style)
    {
        if (string.IsNullOrEmpty(precedingText)) return None;
        var line = precedingText[(precedingText.LastIndexOfAny(['\r', '\n']) + 1)..];
        char Quote(char typed) => style.Fixed(typed, closing: false) is { } open && style.Fixed(typed, closing: true) is { } close && open != close &&
            line.LastIndexOf(open) > line.LastIndexOf(close) ? open : '\0';
        var last = line.TrimEnd();
        return new(Quote('"'), Quote('\''), Bracket(line, style, '(', ')'), Bracket(line, style, '{', '}'), last.Length > 0 && last[^1] < 0x80);
    }

    // 一番内側の閉じていない括弧 (半角と設定で選んだ記号の両方を数える)。一番内側のみを数えるので、入れ子をまたいで確定すると外側の閉じがずれる
    // ((a （ の後ろの kyou)) は (a （きょう）） になる。まれなので直していない)
    private static char Bracket(string line, SymbolStyle style, char open, char close)
    {
        if (style.Fixed(open, closing: false) is not { } fixedOpen || style.Fixed(close, closing: true) is not { } fixedClose) return '\0';
        var opened = new Stack<char>();
        foreach (var c in line)
        {
            if (c == open || c == fixedOpen) opened.Push(c);
            else if (c == close || c == fixedClose) opened.TryPop(out _);
        }
        return opened.TryPeek(out var innermost) ? innermost : '\0';
    }
}
