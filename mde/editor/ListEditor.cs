// ListEditor.cs
//
// mde (Markdown インラインエディタ) の一部。
// 箇条書き・順序付きリストの編集を担当するクラス。段落からリスト項目への変換、
// Enterキーでの項目追加/リスト脱出、Tab/Shift+Tabでの字下げ・字下げ解除を扱う。

using mde.common;
using mde.logger;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace mde.editor
{
    /// <summary>
    /// 箇条書き・順序付きリストの編集機能一式。MainWindowとは疎結合で、Editor本体・
    /// 「元テキスト保持」の追跡役・プログラム的変更ラップ用のdelegateだけを受け取って動作する。
    /// </summary>
    public class ListEditor
    {
        private readonly RichTextBox m_editor;
        private readonly OriginalTextTracker m_originalTextTracker;
        private readonly Action<Action> m_runAsProgrammaticChange;
        private readonly Func<bool> m_uniformMarkerStyleFlg;

        /// <summary>
        /// ListEditorを構築する。
        /// </summary>
        /// <param name="a_editor">編集対象のRichTextBox。</param>
        /// <param name="a_originalTextTracker">「元テキスト保持」の追跡役。</param>
        /// <param name="a_runAsProgrammaticChange">処理を「プログラムによる変更」として実行するdelegate。</param>
        /// <param name="a_uniformMarkerStyleFlg">メニュー「表示」→「箇条書きの記号」の
        /// 現在の状態を返すデリゲート。true＝段数によらずすべての階層で同じ記号（Disc）を使う、
        /// false＝WPF標準の割り当て（1段目Disc・2段目Circle・3段目以降Box）。省略時（null）は
        /// false（従来動作）として扱う。詳細はBlockStyles.UnorderedMarkerStyleForDepth参照。</param>
        public ListEditor(RichTextBox a_editor, OriginalTextTracker a_originalTextTracker,
            Action<Action> a_runAsProgrammaticChange, Func<bool> a_uniformMarkerStyleFlg = null)
        {
            this.m_editor = a_editor;
            this.m_originalTextTracker = a_originalTextTracker;
            this.m_runAsProgrammaticChange = a_runAsProgrammaticChange;
            this.m_uniformMarkerStyleFlg = a_uniformMarkerStyleFlg;
        }

        /// <summary>段落がリスト項目に含まれているかどうかを調べる。</summary>
        /// <param name="a_para">調べる段落。</param>
        /// <param name="a_liRf">含まれているListItem（見つかった場合）。</param>
        /// <param name="a_parentListRf">そのListItemを含むList（見つかった場合）。</param>
        /// <returns>リスト項目の段落であれば true。</returns>
        public bool IsInListItem(Paragraph a_para, out ListItem a_liRf, out List a_parentListRf)
        {
            a_liRf = a_para.Parent as ListItem;
            if (null != a_liRf)
            {
                a_parentListRf = a_liRf.Parent as List;
                return null != a_parentListRf;
            }
            a_parentListRf = null;
            return false;
        }

        /// <summary>調査用ログで空白文字が見えるよう、半角スペースとノーブレークスペースを
        /// 目に見える記号に置き換える。</summary>
        /// <param name="a_text">元のテキスト。</param>
        /// <returns>空白を可視化したテキスト。</returns>
        private static string VisualizeForLog(string a_text)
        {
            return a_text.Replace(" ", "[SP]").Replace("\u00A0", "[NBSP]").Replace("\r", "[CR]").Replace("\n", "[LF]");
        }

        /// <summary>指定した位置から、実際の文字数で数えてa_charCount文字分だけ先へ進んだ位置を
        /// 返す。TextPointer.GetPositionAtOffsetの「オフセット」はWPF内部のシンボリックな単位で、
        /// 複数のRunにまたがる段落では実際の文字数と1対1に対応しないため、1シンボリック単位ずつ
        /// 進めながら各ステップのTextRange.Textの長さ（Run境界をまたぐだけなら0）を積算し、
        /// 目的の文字数に達するまで続ける。</summary>
        /// <param name="a_start">開始位置。</param>
        /// <param name="a_charCount">進みたい実際の文字数。</param>
        /// <returns>a_charCount文字分先へ進んだ位置（それ以上進めない場合は進めるところまで）。</returns>
        private static TextPointer AdvanceByCharCount(TextPointer a_start, int a_charCount)
        {
            TextPointer pos = a_start;
            int consumed = 0;
            while (consumed < a_charCount)
            {
                TextPointer next = pos.GetPositionAtOffset(1, LogicalDirection.Forward);
                if (null == next)
                {
                    break;
                }
                consumed += new TextRange(pos, next).Text.Length;
                pos = next;
            }
            return pos;
        }

        /// <summary>段落をリスト項目（新規または既存リストへの追加）に変換する。</summary>
        /// <param name="a_p">変換する段落。先頭の記号（+スペース）部分だけを取り除き、それ以降に
        /// 既にあった内容（記述済みの行の先頭に後から記号を書き足した場合など）はそのまま
        /// リスト項目の内容として引き継ぐ。</param>
        /// <param name="a_marker">箇条書き記号（"*"または"-"）。順序付きリストの場合はnull。</param>
        /// <param name="a_orderedFlg">順序付きリストなら true、箇条書きなら false。</param>
        /// <param name="a_markerTextLength">段落先頭から取り除く記号部分の文字数（箇条書きなら
        /// 記号1文字＋スペース1文字で2、順序付きリストなら「数字＋ピリオド＋スペース」の
        /// 文字数）。</param>
        public void ConvertParagraphToListItem(Paragraph a_p, string a_marker, bool a_orderedFlg, int a_markerTextLength)
        {
            m_runAsProgrammaticChange(() =>
            {
                Block prev = a_p.PreviousBlock;
                Block next = a_p.NextBlock;

                // 空白を可視化したうえで、変換前・記号除去直後・余分な空白除去後の段落内容を記録する。
                DebugLogger.Log(
                    $"ConvertParagraphToListItem: 変換前 markerTextLength={a_markerTextLength} text=[" +
                    VisualizeForLog(new TextRange(a_p.ContentStart, a_p.ContentEnd).Text) + "]");

                // 変換のきっかけとなった記号部分だけを段落の先頭から取り除く。それ以降の内容は
                // 書式ごとそのまま残る。
                TextPointer markerEnd = AdvanceByCharCount(a_p.ContentStart, a_markerTextLength);
                new TextRange(a_p.ContentStart, markerEnd).Text = "";

                DebugLogger.Log(
                    "ConvertParagraphToListItem: 記号除去直後 text=[" +
                    VisualizeForLog(new TextRange(a_p.ContentStart, a_p.ContentEnd).Text) + "]");

                // 記号の直後に余分な半角スペースが残ることがあるため、リスト項目の内容が空白から
                // 始まらないよう残っていれば追加で取り除く。
                while (true)
                {
                    TextPointer afterOne = AdvanceByCharCount(a_p.ContentStart, 1);
                    if (0 == afterOne.CompareTo(a_p.ContentStart))
                    {
                        break;
                    }
                    string leadChar = new TextRange(a_p.ContentStart, afterOne).Text;
                    if (" " != leadChar && "\u00A0" != leadChar)
                    {
                        break;
                    }
                    new TextRange(a_p.ContentStart, afterOne).Text = "";
                }

                DebugLogger.Log(
                    "ConvertParagraphToListItem: 空白除去後 text=[" +
                    VisualizeForLog(new TextRange(a_p.ContentStart, a_p.ContentEnd).Text) + "]");

                // フォーカス・キャレットのある「生きた」Paragraphを文書構造から外して別の親へ
                // 付け替えると、IMEの内部状態が壊れることがあるため、a_p自身は再利用せず新しく
                // Paragraphを作り、中身（Inline、書式ごと）だけを移し替える。a_pは破棄する。
                var newP = new Paragraph();
                BlockStyles.ApplyHeadingStyle(newP, 0);
                newP.Margin = new Thickness(0);
                foreach (var inline in a_p.Inlines.ToList())
                {
                    a_p.Inlines.Remove(inline);
                    newP.Inlines.Add(inline);
                }

                m_editor.Document.Blocks.Remove(a_p);
                var newLi = new ListItem(newP);

                if (prev is List prevList &&
                    (prevList.MarkerStyle == TextMarkerStyle.Decimal) == a_orderedFlg)
                {
                    prevList.ListItems.Add(newLi);
                }
                else
                {
                    var list = new List
                    {
                        MarkerStyle = a_orderedFlg ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Tag = a_orderedFlg ? null : a_marker
                    };
                    list.ListItems.Add(newLi);
                    if (null != next)
                    {
                        m_editor.Document.Blocks.InsertBefore(next, list);
                    }
                    else if (null != prev)
                    {
                        m_editor.Document.Blocks.InsertAfter(prev, list);
                    }
                    else
                    {
                        m_editor.Document.Blocks.Add(list);
                    }
                }
                m_editor.CaretPosition = newP.ContentStart;
            });
            FinishCaretMoveToNewParagraph();
        }

        /// <summary>リスト項目内の段落先頭に入力された"[ ] "/"[x] "をタスクリストのチェックボックスに
        /// 変換する（ライブ入力時用）。MarkdownConverter.BuildNestedListのバッチ変換と対になる処理。
        /// ConvertParagraphToListItem等と同様、記号部分だけを取り除き、それ以降の内容は書式ごと
        /// そのまま残す。</summary>
        /// <param name="a_p">変換する段落（リスト項目直下のもの。表のセルの先頭の段落にも使う）。</param>
        /// <param name="a_checked">"[x] "ならtrue、"[ ] "ならfalse。</param>
        /// <param name="a_markerTextLength">段落先頭から取り除く記号部分の文字数
        /// （"[ ] "/"[x] "はいずれも4文字）。</param>
        public void ConvertListItemTextToTaskCheckbox(Paragraph a_p, bool a_checked, int a_markerTextLength)
        {
            m_runAsProgrammaticChange(() =>
            {
                DebugLogger.Log(
                    "ConvertListItemTextToTaskCheckbox: 変換前 markerTextLength=" + a_markerTextLength +
                    " text=[" + VisualizeForLog(GetParagraphPlainText(a_p)) + "]");

                // ConvertParagraphToListItem等が使うAdvanceByCharCount（TextPointerのオフセットを
                // 積算する方式）はここでは使えない。a_pはリスト項目直下の段落で、行頭の「・」等の
                // マーカーは見た目上の記号でInlinesの一部ではないが、TextPointer.GetPositionAtOffset
                // ではこのマーカー分も一緒に数えてしまうことがある（GetSafeRangeTextの説明にある
                // 既知の挙動と同根）。そのためTextPointer・TextRangeは使わず、Inlines（Run・Span）の
                // Textプロパティを直接、実際の文字数分だけ切り詰める。
                RemoveLeadingCharacters(a_p, a_markerTextLength);

                DebugLogger.Log(
                    "ConvertListItemTextToTaskCheckbox: 記号除去直後 text=[" +
                    VisualizeForLog(GetParagraphPlainText(a_p)) + "]");

                var container = BlockStyles.CreateTaskCheckboxContainer(a_checked);
                if (a_p.Inlines.Count > 0)
                {
                    a_p.Inlines.InsertBefore(a_p.Inlines.FirstInline, container);
                }
                else
                {
                    a_p.Inlines.Add(container);
                    // 段落の中身がInlineUIContainer（チェックボックス）だけだと、行の高さがその
                    // UIElement自身の大きさ（15px）基準になり、本文のフォント・行間から決まる
                    // 本来の高さより低くなる。空のRunを一緒に入れることで、常に文字用のフォント
                    // 情報を持つ要素が存在するようにし、行の高さを本文と揃える。見た目にも
                    // Markdown書き出しにも影響しない。
                    a_p.Inlines.Add(new Run(""));
                }
                // 記号除去前に既存の内容があった場合、キャレットはチェックボックスの直後（＝
                // 残った内容の先頭）に置く。ContentEndだと内容の末尾まで飛んでしまう。
                m_editor.CaretPosition = container.ElementEnd;
            });
            FinishCaretMoveToNewParagraph();
        }

        /// <summary>段落の内容から、実際の文字数で数えて先頭a_charCount文字分だけを取り除く。
        /// ConvertListItemTextToTaskCheckboxの説明にある通り、リスト項目直下の段落では
        /// TextPointer経由の文字数カウントが行頭のマーカー記号を巻き込んでしまうことがある
        /// ため、TextPointer・TextRangeを一切使わず、Inlines（Run・入れ子のSpan）のText
        /// プロパティを直接操作することで、実際の内容の文字数だけを確実に取り除く。</summary>
        /// <param name="a_p">対象の段落。</param>
        /// <param name="a_charCount">先頭から取り除く実際の文字数。</param>
        private static void RemoveLeadingCharacters(Paragraph a_p, int a_charCount)
        {
            int remaining = a_charCount;
            while (remaining > 0)
            {
                Inline first = a_p.Inlines.FirstInline;
                if (null == first)
                {
                    break;
                }
                if (first is Run run)
                {
                    if (run.Text.Length <= remaining)
                    {
                        remaining -= run.Text.Length;
                        a_p.Inlines.Remove(run);
                    }
                    else
                    {
                        run.Text = run.Text.Substring(remaining);
                        remaining = 0;
                    }
                }
                else if (first is Span span)
                {
                    remaining = RemoveLeadingCharactersFromSpan(span, remaining);
                    if (0 == span.Inlines.Count)
                    {
                        a_p.Inlines.Remove(span);
                    }
                }
                else
                {
                    // Run・Span以外（InlineUIContainer等）は文字を持たないため、これ以上は
                    // 取り除けない。想定外の状態のため、無限ループを避けてここで打ち切る。
                    break;
                }
            }
        }

        /// <summary>RemoveLeadingCharactersのSpan（入れ子の書式付き範囲）向けの補助。Span内の
        /// 先頭から実際の文字数でa_charCount文字分を取り除き、取り切れなかった残りの文字数を
        /// 返す（Span内の内容だけでは足りなかった場合。呼び出し元が続きの兄弟Inlineへ進む）。</summary>
        /// <param name="a_span">対象のSpan。</param>
        /// <param name="a_charCount">取り除きたい実際の文字数。</param>
        /// <returns>Span内で取り切れずに残った文字数（0なら過不足なく取り切れた）。</returns>
        private static int RemoveLeadingCharactersFromSpan(Span a_span, int a_charCount)
        {
            int remaining = a_charCount;
            while (remaining > 0)
            {
                Inline first = a_span.Inlines.FirstInline;
                if (null == first)
                {
                    break;
                }
                if (first is Run run)
                {
                    if (run.Text.Length <= remaining)
                    {
                        remaining -= run.Text.Length;
                        a_span.Inlines.Remove(run);
                    }
                    else
                    {
                        run.Text = run.Text.Substring(remaining);
                        remaining = 0;
                    }
                }
                else if (first is Span nestedSpan)
                {
                    remaining = RemoveLeadingCharactersFromSpan(nestedSpan, remaining);
                    if (0 == nestedSpan.Inlines.Count)
                    {
                        a_span.Inlines.Remove(nestedSpan);
                    }
                }
                else
                {
                    break;
                }
            }
            return remaining;
        }

        /// <summary>
        /// 新しく作った段落へCaretPositionを合わせた直後に呼ぶ後始末処理。レイアウト未計算の
        /// 段落へキャレットを合わせた直後にIME入力を始めると変換確定が反映されないため、
        /// UpdateLayoutでレイアウトを確定させ、Keyboard.ClearFocus()→Focus()でフォーカスを
        /// 当て直してIME関連付けを作り直す（既にフォーカスがある状態でFocus()だけ呼んでも
        /// 効果がない）。
        /// </summary>
        private void FinishCaretMoveToNewParagraph()
        {
            m_editor.UpdateLayout();
            ImeCaretMoveHelper.RefocusEditor(m_editor);
        }

        /// <summary>リスト項目自身のテキストを取得する（入れ子のサブリストは含まない）。
        /// マーカー記号を拾ってしまうTextRangeではなく、Inlinesを直接読むため安全。項目は
        /// 複数の「自分自身の段落」を持ちうる（CreateOrExitListItem参照）ため、入れ子のサブ
        /// リストが現れるまでのすべての段落からテキストを集める。</summary>
        /// <param name="a_li">調べる項目。</param>
        /// <returns>トリム済みのテキスト。画像だけがあり文字がない場合はゼロ幅スペース1文字。</returns>
        public string GetOwnListItemText(ListItem a_li)
        {
            var sb = new StringBuilder();
            bool imageFoundFlg = false;
            foreach (Block block in a_li.Blocks)
            {
                if (block is List)
                {
                    break; // \u5165\u308C\u5B50\u306E\u30B5\u30D6\u30EA\u30B9\u30C8\u3088\u308A\u5F8C\u308D\u306F\u5BFE\u8C61\u5916
                }
                if (block is Paragraph ownPara)
                {
                    AppendPlainInlineText(ownPara.Inlines, sb);
                    if (HasDescendantImage(ownPara))
                    {
                        imageFoundFlg = true;
                    }
                }
            }
            string t = sb.ToString().Trim();
            if (0 == t.Length && imageFoundFlg)
            {
                return "\u200B";
            }
            return t;
        }

        /// <summary>段落自身のプレーンテキストを取得する（Inlinesを直接読むため、TextRange.Textの
        /// ようにリスト項目のマーカー記号（「1.」や「•」）を文字として拾ってしまう問題が起きない）。
        /// `GetOwnListItemText`と異なりトリムしない生のテキストを返す（末尾の空白の有無を
        /// 呼び出し元が判定できるようにするため）。</summary>
        /// <param name="a_p">対象の段落。</param>
        /// <returns>Inlinesのプレーンテキストをそのまま連結した文字列（トリムなし）。</returns>
        public string GetParagraphPlainText(Paragraph a_p)
        {
            var sb = new StringBuilder();
            AppendPlainInlineText(a_p.Inlines, sb);
            return sb.ToString();
        }

        /// <summary>Inlinesコレクションの中の、Runのリテラルテキストだけを連結する
        /// （Spanは再帰的にたどり、LineBreakは改行として扱う）。TextRange.Textと違い、
        /// リスト項目のマーカー記号を文字として拾ってしまうことがない。</summary>
        /// <param name="a_inlines">対象のInlineコレクション。</param>
        /// <param name="a_sb">追記先のStringBuilder。</param>
        private void AppendPlainInlineText(InlineCollection a_inlines, StringBuilder a_sb)
        {
            foreach (Inline inline in a_inlines)
            {
                if (inline is Run run)
                {
                    a_sb.Append(run.Text);
                }
                else if (inline is Span span)
                {
                    AppendPlainInlineText(span.Inlines, a_sb);
                }
                else if (inline is LineBreak)
                {
                    a_sb.Append('\n');
                }
            }
        }

        private bool HasDescendantImage(Paragraph a_p)
        {
            foreach (Inline inline in a_p.Inlines)
            {
                if (InlineContainsImage(inline))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>指定したInlineが画像を含むかどうかを調べる。チェックボックス
        /// （InlineUIContainer＋CheckBox）は対象に含めない。含めてしまうと、文字を持たない
        /// タスク項目（チェックボックスだけの項目）がEnterキーで空項目とみなされず、
        /// リストを抜けられなくなるため。</summary>
        private bool InlineContainsImage(Inline a_inline)
        {
            if (a_inline is InlineUIContainer iuc && iuc.Child is Image)
            {
                return true;
            }
            if (a_inline is Span span)
            {
                foreach (Inline child in span.Inlines)
                {
                    if (InlineContainsImage(child))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 指定したListが何段目のネストにあるかを返す（1段目＝ネストなしなら1、
        /// 2段目なら2、以下同様）。
        /// </summary>
        /// <param name="a_list">調べたいList。</param>
        /// <returns>ネストの段数（1始まり）。</returns>
        private int GetListNestingDepth(List a_list)
        {
            int depth = 1;
            DependencyObject cursor = a_list.Parent;
            while (cursor is ListItem ownerLi)
            {
                depth++;
                cursor = (ownerLi.Parent as List)?.Parent;
            }
            return depth;
        }

        /// <summary>リスト項目内でのEnterキー処理。項目が空ならリストを抜けて新しい通常の段落を
        /// 作り、空でなければ新しい項目を後ろに追加する（キャレットが項目の文字列の途中に
        /// あった場合は、キャレットより後ろの文字列を新しい項目へ移す）。</summary>
        /// <param name="a_li">現在の項目。</param>
        /// <param name="a_parentList">現在の項目を含むList。</param>
        public void HandleListEnter(ListItem a_li, List a_parentList)
        {
            DebugLogger.Log($"HandleListEnter: 呼び出し depth={GetListNestingDepth(a_parentList)} MarkerStyle={a_parentList.MarkerStyle}");

            // ネストしたリスト（2段目以降）でだけ、新しい項目作成直後にIME入力を始めると変換候補が
            // 確定できなくなるため、1段目は同期的にドキュメントを書き換え、ネストしたリストは
            // キー入力処理から切り離したタイミングで書き換える（ImeCaretMoveHelper.ScheduleCaretMove）。
            bool nestedFlg = a_parentList.Parent is ListItem;

            // 入れ子の空の項目で Enter：1段上に戻す（Shift+Tab と同じ。mdew と同じ）。続けて Enter を押すと、さらに1段上に
            // 戻り、1段目ではリストを抜ける（リストの途中なら、そこでリストを2つに分ける。CreateOrExitListItem）
            if (nestedFlg && IsEmptyItemForEnter(a_li))
            {
                OutdentListItem(a_li, a_parentList);
                return;
            }

            m_originalTextTracker.InvalidateForBlock(a_parentList);

            if (nestedFlg)
            {
                int depth = GetListNestingDepth(a_parentList);
                ImeCaretMoveHelper.ScheduleCaretMove(
                    m_editor,
                    () =>
                    {
                        // 遅らせている間に続けて打たれたキー（Tabでの字下げ等）で、項目が別のリストへ
                        // 移っていたり、削除されていたりすることがある。その場合に元のリストのまま
                        // 処理すると例外（'ListItem' PreviousSibling は、この TextElementCollection に
                        // 属していません）になるため、今の親のリストで処理し、項目が無ければ何もしない。
                        if (!(a_li.Parent is List currentList))
                        {
                            return;
                        }
                        m_runAsProgrammaticChange(() =>
                        {
                            Paragraph targetPara = CreateOrExitListItemInUndoUnit(a_li, currentList);
                            m_editor.CaretPosition = GetCaretPositionForNewListParagraph(targetPara);
                        });
                    },
                    System.Math.Max(1, depth - 1),
                    a_cycleFocus: true);
            }
            else
            {
                m_runAsProgrammaticChange(() =>
                {
                    Paragraph targetPara = CreateOrExitListItemInUndoUnit(a_li, a_parentList);
                    m_editor.CaretPosition = GetCaretPositionForNewListParagraph(targetPara);
                });
                FinishCaretMoveToNewParagraph();
            }
        }

        /// <summary>
        /// 箇条書き項目の2つ目以降の段落（Shift+Enterや、空の項目でのBackSpaceでできる、項目の
        /// 続きの行）の先頭でBackSpaceが押された時、その段落を同じ項目の前の段落の末尾へつなげる
        /// （mdew・mdee と同じ）。WPF標準の動作に任せると、続きの行が1段浅い新しい項目
        /// （1段目なら箇条書きの外の段落）に変わり、入れ子のリストが途中で分断されていた。
        /// 項目の最初の段落の先頭でのBackSpace（項目を前の項目の続きの行にする）は、これまで
        /// 通りWPF標準の動作に任せる。
        /// </summary>
        /// <param name="a_para">キャレットのある段落。</param>
        /// <returns>つなげた場合はtrue（呼び出し側はキー入力を処理済みにする）。</returns>
        public bool TryMergeContinuationParagraphOnBackspace(Paragraph a_para)
        {
            if (!m_editor.Selection.IsEmpty || !(a_para.Parent is ListItem li) || !(li.Parent is List parentList))
            {
                return false;
            }
            if (!(a_para.PreviousBlock is Paragraph prevPara) || prevPara.Parent != li)
            {
                return false;
            }
            TextPointer caret = m_editor.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
            TextPointer paraStart = a_para.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            if (0 != caret.CompareTo(paraStart))
            {
                return false;
            }

            List topList = parentList;
            DependencyObject cursor = parentList.Parent;
            while (cursor is ListItem ownerLi && ownerLi.Parent is List ownerList)
            {
                topList = ownerList;
                cursor = ownerList.Parent;
            }
            m_originalTextTracker.InvalidateForBlock(topList);

            m_runAsProgrammaticChange(() =>
            {
                var moved = a_para.Inlines.ToList();
                Inline firstMoved = moved.FirstOrDefault(i => !(i is Run r) || 0 < r.Text.Length);
                foreach (Inline inline in moved)
                {
                    a_para.Inlines.Remove(inline);
                    prevPara.Inlines.Add(inline);
                }
                li.Blocks.Remove(a_para);
                m_editor.CaretPosition = null != firstMoved
                    ? (firstMoved is Run firstRun ? firstRun.ContentStart : firstMoved.ElementStart)
                    : prevPara.ContentEnd;
            });
            m_editor.UpdateLayout();
            ImeCaretMoveHelper.TryClearSuggestedX(m_editor);
            return true;
        }

        /// <summary>Enterキーで新しく作った段落へキャレットを合わせる際の位置を決める。
        /// 段落の先頭がタスクチェックボックス（InlineUIContainer）で始まっている場合は
        /// その直後（ContentEnd）へ、そうでなければ段落の先頭（ContentStart）へ合わせる。</summary>
        /// <param name="a_para">キャレットを合わせる先の段落。</param>
        /// <returns>合わせるべきTextPointer。</returns>
        private TextPointer GetCaretPositionForNewListParagraph(Paragraph a_para)
        {
            // 先頭がタスクチェックボックスの場合、キャレットはその直後（ElementEnd）に置く。
            // 段落全体のContentEndだと持ち越した文字列の末尾まで飛んでしまうため
            // （ConvertListItemTextToTaskCheckboxと同じ考え方）。
            return (a_para.Inlines.FirstInline is InlineUIContainer iuc) ? iuc.ElementEnd : a_para.ContentStart;
        }

        /// <summary>Enter で1段上に戻す・リストを分ける対象の、空の項目か（項目自身の文字が無く、入れ子のリスト・項目の中の
        /// 表も持たない。チェックボックスだけの項目も空とみなす）。項目の中の表の右下の外での Enter
        /// （MainWindow.TryHandleEnterAfterNestedTable）は、表を持つので対象外（次の項目を作る）。</summary>
        /// <param name="a_li">項目。</param>
        /// <returns>空の項目なら true。</returns>
        private bool IsEmptyItemForEnter(ListItem a_li)
        {
            return a_li.Blocks.All(block => block is Paragraph) && 0 == GetOwnListItemText(a_li).Length;
        }

        /// <summary>Enterによるリスト構造の変更を、RichTextBoxのUndoで1操作としてまとめる。</summary>
        private Paragraph CreateOrExitListItemInUndoUnit(ListItem a_li, List a_parentList)
        {
            m_editor.BeginChange();
            try
            {
                return CreateOrExitListItem(a_li, a_parentList);
            }
            finally
            {
                m_editor.EndChange();
            }
        }

        /// <summary>
        /// HandleListEnterの本体：項目が空ならリストを抜けて新しい通常の段落を作り、空でなければ
        /// 新しい項目を後ろに追加する。項目の文字列の途中にキャレットがある場合は、キャレットより
        /// 後ろの内容（書式ごと）を新しい項目へ移す（キャレットが項目の末尾にあった場合は、
        /// これまで通り新しい項目は空になる）。呼び出し元（同期／ImeCaretMoveHelper経由の
        /// 遅延の両方）から共通で使う。
        /// </summary>
        /// <param name="a_li">現在の項目。</param>
        /// <param name="a_parentList">現在の項目を含むList。</param>
        /// <returns>キャレットを移す先の新しい段落。</returns>
        private Paragraph CreateOrExitListItem(ListItem a_li, List a_parentList)
        {
            // リスト項目の本文先頭でEnterを押した場合は、空の項目を現在の項目の前に作る。
            // 特に現在の項目が末尾にサブリストを持つ場合、通常の後方分割処理はサブリストを
            // 理由に本文分割をスキップするため、空項目がサブリスト全体の後ろにできてしまう。
            // 本文とサブリストをそのまま保ち、空項目だけを前に挿入する。
            Paragraph caretPara = m_editor.CaretPosition?.Paragraph;
            // 項目の2つ目以降の段落（続きの行）の先頭では、これまで通りその位置で分ける。
            if (null != caretPara && caretPara.Parent == a_li && ReferenceEquals(caretPara, a_li.Blocks.FirstBlock) &&
                GetOwnListItemText(a_li).Length > 0 &&
                IsCaretAtParagraphStart(caretPara, m_editor.CaretPosition))
            {
                var emptyPara = new Paragraph { Margin = new Thickness(0) };
                a_parentList.ListItems.InsertBefore(a_li, new ListItem(emptyPara));
                // 新しい空項目ではなく、元の文字列（Enter後の2行目）の先頭へキャレットを置く。
                return caretPara;
            }

            // 項目はShift+Enterによる段落分割（InsertParagraphSplitAtCaret）で、入れ子のサブリストが
            // 無くても複数の「自分自身の段落」を持ちうるため、「Blocks.Count > 1」だけでは入れ子判定
            // にならない。OutdentListItemと同様、Blocks.LastBlockが実際にListかどうかで判定する。
            bool hasNestedListFlg = a_li.Blocks.Count > 0 && a_li.Blocks.LastBlock is List;
            bool isEmptyFlg = !hasNestedListFlg && 0 == GetOwnListItemText(a_li).Length;
            DebugLogger.Log($"CreateOrExitListItem: 実行 isEmptyFlg={isEmptyFlg} hasNestedListFlg={hasNestedListFlg}");

            if (!(a_parentList.Parent is ListItem) && !ReferenceEquals(a_parentList.ListItems.LastListItem, a_li) &&
                IsEmptyItemForEnter(a_li))
            {
                // 1段目のリストの途中の空の項目で Enter：そこでリストを2つに分け、間に空の段落を作る（後ろの項目は、新しい
                // リストへ移す）。その段落で「# 」と打てば、リストの途中に見出しを入れられる（mdew と同じ）
                return SplitListAtEmptyItem(a_li, a_parentList);
            }

            if (isEmptyFlg)
            {
                List topList = a_parentList;
                DependencyObject cursor = a_parentList.Parent;
                while (cursor is ListItem ownerLi)
                {
                    topList = ownerLi.Parent as List;
                    cursor = topList?.Parent;
                }

                var newPara = new Paragraph();
                m_editor.Document.Blocks.InsertAfter(topList, newPara);

                a_parentList.ListItems.Remove(a_li);
                if (0 == a_parentList.ListItems.Count)
                {
                    RemoveEmptyList(a_parentList);
                }
                return newPara;
            }
            else
            {
                // ListItemCollectionはBlockCollection等と同じくInsertAfterを持つため、新しい
                // 項目1つをa_liの直後に挿入するだけで済み、既存の項目には触れない（Clear()して
                // 全項目を作り直す必要はない）。
                var newPara = new Paragraph { Margin = new Thickness(0) };
                bool taskCheckboxFlg = IsTaskCheckboxItem(a_li);

                // Enterを押す前の項目がタスクチェックボックス項目だった場合、新しい項目にも
                // 未チェックのチェックボックスをあらかじめ入れておく（文字列を分割で持ち越す
                // 場合も、持ち越さない場合も、新しい項目自体はタスク項目として続ける）。
                if (taskCheckboxFlg)
                {
                    newPara.Inlines.Add(BlockStyles.CreateTaskCheckboxContainer(false));
                }

                // 項目自身の段落の中で、キャレットより後ろの内容を
                // 新しい項目へ移す。項目は複数の自分自身の段落を持ちうる（上記hasNestedListFlgの
                // 説明参照）ため、常にBlocks.FirstBlockではなくキャレットが実際にある段落を対象
                // にし（見つからなければFirstBlockへフォールバック）、その段落より後ろにある
                // 段落やサブリストを新しい項目へ移して、後半の内容とその子項目を保つ。
                var trailingBlocks = new List<Block>();
                {
                    TextPointer caret = m_editor.CaretPosition;
                    Paragraph caretOwnPara = caret?.Paragraph;
                    if (null == caretOwnPara || caretOwnPara.Parent != a_li)
                    {
                        caretOwnPara = a_li.Blocks.FirstBlock as Paragraph;
                    }
                    if (null != caretOwnPara &&
                        0 <= caret.CompareTo(caretOwnPara.ContentStart) && 0 <= caretOwnPara.ContentEnd.CompareTo(caret))
                    {
                        foreach (Inline movedInline in SplitInlinesAtCaret(caretOwnPara.Inlines, caret))
                        {
                            newPara.Inlines.Add(movedInline);
                        }

                        bool foundFlg = false;
                        foreach (Block block in a_li.Blocks.ToList())
                        {
                            if (block == caretOwnPara)
                            {
                                foundFlg = true;
                                continue;
                            }
                            if (foundFlg)
                            {
                                trailingBlocks.Add(block);
                            }
                        }
                        foreach (Block trailingBlock in trailingBlocks)
                        {
                            a_li.Blocks.Remove(trailingBlock);
                        }
                    }
                }

                if (taskCheckboxFlg && 1 == newPara.Inlines.Count)
                {
                    // 持ち越された文字列が無かった場合は、これまで通り空のRunも入れておく
                    // （理由はConvertListItemTextToTaskCheckbox参照）。
                    newPara.Inlines.Add(new Run(""));
                }

                var newLi = new ListItem(newPara);
                foreach (Block trailingBlock in trailingBlocks)
                {
                    newLi.Blocks.Add(trailingBlock);
                }
                a_parentList.ListItems.InsertAfter(a_li, newLi);
                return newPara;
            }
        }

        /// <summary>
        /// 1段目のリストの途中の空の項目で Enter を押した時（CreateOrExitListItem）：空の項目を消して、そこでリストを2つに分け、
        /// 間に空の段落を作る。後ろの項目（その入れ子のリストも）は、同じ種類（箇条書き・番号付き、記号）の新しいリストへ移す。
        /// 段落を空のまま保存すると、次に開いた時は1つのリストに戻る（Markdown では、空行だけではリストが分かれないため）。
        /// </summary>
        /// <param name="a_li">空の項目。</param>
        /// <param name="a_parentList">空の項目を含む、1段目のリスト。</param>
        /// <returns>キャレットを移す先の、間に作った段落。</returns>
        private Paragraph SplitListAtEmptyItem(ListItem a_li, List a_parentList)
        {
            var movedItems = new List<ListItem>();
            bool afterFlg = false;
            foreach (ListItem item in a_parentList.ListItems)
            {
                if (afterFlg)
                {
                    movedItems.Add(item);
                }
                else if (ReferenceEquals(item, a_li))
                {
                    afterFlg = true;
                }
            }

            var newPara = new Paragraph();
            var restList = new List { MarkerStyle = a_parentList.MarkerStyle, Tag = a_parentList.Tag };
            a_parentList.SiblingBlocks.InsertAfter(a_parentList, newPara);
            newPara.SiblingBlocks.InsertAfter(newPara, restList);

            a_parentList.ListItems.Remove(a_li);
            foreach (ListItem item in movedItems)
            {
                a_parentList.ListItems.Remove(item);
                restList.ListItems.Add(item);
            }
            // 新しいリストの最初の項目の前の空の行（BlockStyles.ApplyListItemGap）は、リストの先頭では意味が無いので消す
            movedItems[0].ClearValue(ListItem.MarginProperty);

            if (0 == a_parentList.ListItems.Count)
            {
                // 空の項目がリストの最初の項目だった（前に項目が残らない）
                a_parentList.SiblingBlocks.Remove(a_parentList);
            }
            return newPara;
        }

        /// <summary>キャレットが段落の先頭（最初の本文文字より前）にあるかを判定する。</summary>
        private static bool IsCaretAtParagraphStart(Paragraph a_para, TextPointer a_caret)
        {
            if (null == a_caret)
            {
                return false;
            }
            TextPointer caret = a_caret.GetInsertionPosition(LogicalDirection.Forward);
            TextPointer start = a_para.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            return 0 >= caret.CompareTo(start);
        }

        /// <summary>指定したInlineCollection（項目自身の段落、または入れ子のSpanの中身）から、
        /// キャレット位置より後ろにある内容（書式・Tag・ツールチップ等も含めて丸ごと）だけを
        /// 取り除き、切り出した内容を返す。キャレットがRunの途中にある場合は、そのRunを前後半に
        /// 分割する（前半は元のRunに残し、後半を新しいRunとして切り出す）。
        /// TextPointerのオフセット計算やTextRange.Textでの範囲取得は、リスト項目の段落では行頭の
        /// マーカー記号を巻き込む既知の不具合（GetOwnListItemText・ConvertListItemTextToTaskCheckbox
        /// 参照）があるため使わない。代わりにキャレット起点のTextPointer.GetTextInRunと、Inline
        /// 同士のTextPointer比較（CompareTo）だけで判定する（GetSafeRangeText／
        /// CheckInlineFormatTriggerと同じ、リスト項目内でも安全な方法）。</summary>
        /// <param name="a_inlines">分割対象のInlineCollection。</param>
        /// <param name="a_caret">分割の境目とするキャレット位置。</param>
        /// <returns>キャレットより後ろの内容として取り除かれた、新しいInlineのリスト（元の順序のまま）。</returns>
        /// <remarks>
        /// HeadingCodeBlockEditor.InsertParagraphSplitAtCaret（Shift+Enterでの段落分割）と共有する
        /// ためinternal。インスタンス状態は使わないためstaticでも成立する。
        /// </remarks>
        internal static List<Inline> SplitInlinesAtCaret(InlineCollection a_inlines, TextPointer a_caret)
        {
            var moved = new List<Inline>();
            foreach (Inline inline in a_inlines.ToList())
            {
                if (a_caret.CompareTo(inline.ContentStart) <= 0)
                {
                    // キャレットはこのInlineより前（またはちょうど先頭）：丸ごと後ろ側へ移す
                    a_inlines.Remove(inline);
                    moved.Add(inline);
                }
                else if (a_caret.CompareTo(inline.ContentEnd) >= 0)
                {
                    // キャレットはこのInlineより後ろ（またはちょうど末尾）：このInlineには触れない
                }
                else if (inline is Run run)
                {
                    // キャレットはこのRunの途中：GetTextInRunで実際に取り出した文字列の「長さ」
                    // だけを頼りに、run.Text自身（安全に読める、確定済みの生データ）を後ろから
                    // 切り出す。GetTextInRunが返す文字列の中身そのものではなく長さだけを使う
                    // ことで、万一の取得誤差があっても、少なくとも文字の重複・欠落は起きない
                    // ようにしている。
                    string afterText = a_caret.GetTextInRun(LogicalDirection.Forward);
                    int afterLen = string.IsNullOrEmpty(afterText) ? 0 : Math.Min(afterText.Length, run.Text.Length);
                    if (afterLen > 0 && afterLen < run.Text.Length)
                    {
                        string moveText = run.Text.Substring(run.Text.Length - afterLen);
                        run.Text = run.Text.Substring(0, run.Text.Length - afterLen);
                        moved.Add(CloneRunForSplit(run, moveText));
                    }
                    else if (afterLen >= run.Text.Length && run.Text.Length > 0)
                    {
                        a_inlines.Remove(run);
                        moved.Add(run);
                    }
                    // afterLen == 0の場合：このRunには実質手を触れない
                }
                else if (inline is Span span)
                {
                    List<Inline> innerMoved = SplitInlinesAtCaret(span.Inlines, a_caret);
                    if (innerMoved.Count > 0)
                    {
                        var newSpan = new Span();
                        CopyLocalFormatting(span, newSpan);
                        foreach (Inline m in innerMoved)
                        {
                            newSpan.Inlines.Add(m);
                        }
                        moved.Add(newSpan);
                    }
                    if (0 == span.Inlines.Count)
                    {
                        a_inlines.Remove(span);
                    }
                }
                else
                {
                    // Run・Span以外（InlineUIContainer等）は、キャレットがその内部に入り込むこと
                    // は通常ないはずだが、念のため丸ごと後ろ側へ移す。
                    a_inlines.Remove(inline);
                    moved.Add(inline);
                }
            }
            return moved;
        }

        /// <summary>SplitInlinesAtCaretで、Runの途中をキャレット位置で分割する際、後半用に
        /// 新しく作るRunへ元のRunの書式・Tag・ツールチップを引き継ぐ。TagがLinkInfo（リンクの
        /// メタデータ）の場合、前後半が同じインスタンスを共有すると「リンクを編集」が片方だけ
        /// 書き換えたつもりで両方に反映されてしまう（EditContextLinkはLinkInfoを直接書き換える
        /// ため）ので、別インスタンスとして複製する。それ以外のTagはイミュータブルか分割対象に
        /// なり得ないため、そのまま共有してよい。
        /// 書式は、元のRun自身に設定された値（ローカル値）だけを引き継ぐ（CopyLocalFormatting）。以前は、段落から
        /// 引き継いでいるだけの値（見出しの文字の大きさ・太さ等）まで新しいRunに設定していたため、見出しの途中で
        /// Enterを押して分けた後半を、BackSpaceで本文に戻しても、文字が見出しの大きさ・太さのまま残っていた。</summary>
        /// <param name="a_original">分割元のRun（前半として残る）。</param>
        /// <param name="a_text">後半として新しいRunに持たせるテキスト。</param>
        /// <returns>書式を引き継いだ、後半用の新しいRun。</returns>
        /// <remarks>SplitInlinesAtCaretと同じ理由でinternal。</remarks>
        internal static Run CloneRunForSplit(Run a_original, string a_text)
        {
            object tag = a_original.Tag;
            if (tag is LinkInfo li)
            {
                tag = new LinkInfo
                {
                    Url = li.Url,
                    IsAutoLinkFlg = li.IsAutoLinkFlg,
                    Title = li.Title,
                    IsEmailAutoLinkFlg = li.IsEmailAutoLinkFlg,
                    IsBareEmailFlg = li.IsBareEmailFlg,
                    IsBareUrlFlg = li.IsBareUrlFlg,
                    Styles = li.Styles
                };
            }
            var run = new Run(a_text)
            {
                Tag = tag,
                ToolTip = a_original.ToolTip
            };
            CopyLocalFormatting(a_original, run);
            return run;
        }

        /// <summary>分割で引き継ぐ書式のプロパティ（太字・斜体・下線等・文字の色・背景・フォント・文字の大きさ）。</summary>
        private static readonly DependencyProperty[] s_splitFormattingProperties =
        {
            TextElement.FontWeightProperty,
            TextElement.FontStyleProperty,
            Inline.TextDecorationsProperty,
            TextElement.ForegroundProperty,
            TextElement.BackgroundProperty,
            TextElement.FontFamilyProperty,
            TextElement.FontSizeProperty,
        };

        /// <summary>
        /// 書式（s_splitFormattingProperties）のうち、元の要素自身に設定された値（ローカル値）だけを、新しい要素へ写す
        /// （段落等から引き継いでいるだけの値は写さない。新しい要素も、置いた先の段落から引き継ぐため）。
        /// </summary>
        /// <param name="a_source">元の要素。</param>
        /// <param name="a_target">新しい要素。</param>
        private static void CopyLocalFormatting(Inline a_source, Inline a_target)
        {
            foreach (DependencyProperty property in s_splitFormattingProperties)
            {
                object value = a_source.ReadLocalValue(property);
                if (DependencyProperty.UnsetValue != value && !(value is Expression))
                {
                    a_target.SetValue(property, value);
                }
            }
        }

        /// <summary>指定した項目自身の段落が、タスクリストのチェックボックスで始まっているかを
        /// 調べる（入れ子のサブリストは見ない）。</summary>
        /// <param name="a_li">調べる項目。</param>
        /// <returns>段落の先頭がタスクチェックボックスならtrue。</returns>
        private bool IsTaskCheckboxItem(ListItem a_li)
        {
            return a_li.Blocks.FirstBlock is Paragraph ownPara &&
                ownPara.Inlines.FirstInline is InlineUIContainer iuc &&
                iuc.Child is CheckBox cb &&
                "task-checkbox" == (cb.Tag as string);
        }

        private void RemoveEmptyList(List a_list)
        {
            if (a_list.Parent is ListItem ownerLi)
            {
                ownerLi.Blocks.Remove(a_list);
            }
            else if (a_list.Parent is FlowDocument doc)
            {
                doc.Blocks.Remove(a_list);
            }
        }

        /// <summary>Tabキーでのリスト項目の字下げ。前の兄弟項目の下に新しい入れ子リストを作り、
        /// そこへ移す。</summary>
        /// <param name="a_li">字下げする項目。</param>
        /// <param name="a_parentList">現在の（字下げ前の）親List。</param>
        public void IndentListItem(ListItem a_li, List a_parentList)
        {
            m_originalTextTracker.InvalidateForBlock(a_parentList);
            ListItem prevLi = null;
            foreach (ListItem item in a_parentList.ListItems)
            {
                if (item == a_li)
                {
                    break;
                }
                prevLi = item;
            }
            if (null == prevLi)
            {
                return; // 先頭の項目は字下げできない
            }

            // Listオブジェクトをmde側で手作りすると、IME入力で最初の1文字目の変換候補が確定
            // されない不具合が起きるため、構造変更はWPF標準のEditingCommands.IncreaseIndentation
            // に任せ、mde独自の見た目（MarkerStyle・Tag）はコマンド実行後に既存Listのプロパティ
            // だけを変更して復元する。復元はa_parentListとは別の新しいListが作られた場合のみ
            // 行う（そうでないとa_parentList自身のMarkerStyleを誤って書き換えてしまう）。
            bool parentOrderedFlg = a_parentList.MarkerStyle == TextMarkerStyle.Decimal;
            int beforeCount = a_parentList.ListItems.Count;
            // 字下げする項目が持っていた入れ子のリスト（子の項目）。WPF 標準の字下げは、子の項目を、字下げした項目と同じ段に
            // 並べてしまうため、字下げの後で、元の通り項目の下の入れ子のリストに戻す（RestoreChildListAfterIndent）
            List childList = 1 < a_li.Blocks.Count ? a_li.Blocks.LastBlock as List : null;
            List<string> childTexts = childList?.ListItems.Cast<ListItem>().Select(GetOwnListItemText).ToList();
            bool childOrderedFlg = TextMarkerStyle.Decimal == childList?.MarkerStyle;
            object childTag = childList?.Tag;

            m_runAsProgrammaticChange(() =>
            {
                EditingCommands.IncreaseIndentation.Execute(null, m_editor);

                if (m_editor.CaretPosition?.Paragraph is Paragraph fp &&
                    fp.Parent is ListItem li &&
                    li.Parent is List nestedList &&
                    !ReferenceEquals(nestedList, a_parentList))
                {
                    // マーカーは段数に応じて変える（1段目Disc・2段目Circle・3段目以降Box等）。
                    nestedList.MarkerStyle = parentOrderedFlg
                        ? TextMarkerStyle.Decimal
                        : BlockStyles.UnorderedMarkerStyleForDepth(
                            GetListNestingDepth(nestedList), m_uniformMarkerStyleFlg?.Invoke() ?? false);
                    nestedList.Tag = parentOrderedFlg ? null : ((a_parentList.Tag as string) ?? "*");
                    // Marginも明示的に0にする（MarkdownConverter.BuildNestedListと同じ理由）。
                    // RichTextBoxのStyle（TargetType="List"）が与える既定の下余白をnestedList
                    // 自身にも残すと、字下げを戻した際にこのListの下余白と、最後の項目自身の
                    // 段落が持つ下余白が二重に加算されてしまうため。
                    nestedList.Margin = new Thickness(0);
                    if (null != childTexts && 0 < childTexts.Count && !(li.Blocks.LastBlock is List))
                    {
                        RestoreChildListAfterIndent(li, nestedList, childTexts, childOrderedFlg, childTag);
                    }
                    DebugLogger.Log($"IndentListItem: 字下げ成功（別のListオブジェクトへ移動） " +
                        $"beforeCount={beforeCount} afterParentCount={a_parentList.ListItems.Count}");
                }
                else
                {
                    DebugLogger.Log($"IndentListItem: IncreaseIndentationコマンドが構造を変更しなかった " +
                        $"（字下げ失敗の可能性。AcceptsTab修正の効果を要確認） " +
                        $"beforeCount={beforeCount} afterParentCount={a_parentList.ListItems.Count}");
                }
            });
        }

        /// <summary>
        /// 字下げ（IndentListItem）の後で、字下げした項目の子の項目（WPF 標準の字下げで、項目のすぐ後ろに同じ段の項目として
        /// 並んだもの）を、元の通り項目の下の入れ子のリストに戻す（mdew・mdevc・mdevs と同じく、子の項目は項目と一緒に1段深く
        /// なる）。項目のすぐ後ろの項目が、字下げする前の子の項目と同じ文字でなければ何もしない。
        /// </summary>
        /// <param name="a_li">字下げした項目。</param>
        /// <param name="a_list">字下げした項目のある（字下げした先の）リスト。</param>
        /// <param name="a_childTexts">字下げする前の子の項目の文字（順に）。</param>
        /// <param name="a_childOrderedFlg">子の項目が番号付きのリストだったか。</param>
        /// <param name="a_childTag">子の項目のリストの Tag（箇条書きの記号・番号の振り方）。</param>
        private void RestoreChildListAfterIndent(ListItem a_li, List a_list, List<string> a_childTexts, bool a_childOrderedFlg, object a_childTag)
        {
            List<ListItem> items = a_list.ListItems.Cast<ListItem>().ToList();
            int index = items.IndexOf(a_li);
            if (index < 0 || items.Count < index + 1 + a_childTexts.Count)
            {
                return;
            }
            List<ListItem> children = items.GetRange(index + 1, a_childTexts.Count);
            for (int k = 0; k < children.Count; k++)
            {
                if (GetOwnListItemText(children[k]) != a_childTexts[k])
                {
                    return;
                }
            }
            var childList = new List
            {
                MarkerStyle = a_childOrderedFlg ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                Tag = a_childTag,
                Margin = new Thickness(0)
            };
            foreach (ListItem child in children)
            {
                a_list.ListItems.Remove(child);
                childList.ListItems.Add(child);
            }
            a_li.Blocks.Add(childList);
            RefreshUnorderedMarkerStyles(childList);
        }

        /// <summary>
        /// 箇条書き（番号付きでないリスト）の記号を、段の深さに合わせ直す（1段目Disc・2段目Circle・3段目以降Box等。
        /// BlockStyles.UnorderedMarkerStyleForDepth）。入れ子のリストも同じようにする。字下げ・字下げの解除で、子の項目の
        /// リストの段が変わった時に使う。
        /// </summary>
        /// <param name="a_list">合わせ直すリスト。</param>
        private void RefreshUnorderedMarkerStyles(List a_list)
        {
            if (TextMarkerStyle.Decimal != a_list.MarkerStyle)
            {
                TextMarkerStyle style = BlockStyles.UnorderedMarkerStyleForDepth(
                    GetListNestingDepth(a_list), m_uniformMarkerStyleFlg?.Invoke() ?? false);
                if (style != a_list.MarkerStyle)
                {
                    a_list.MarkerStyle = style;
                }
            }
            foreach (ListItem item in a_list.ListItems)
            {
                foreach (List nested in item.Blocks.OfType<List>())
                {
                    RefreshUnorderedMarkerStyles(nested);
                }
            }
        }

        /// <summary>Shift+Tabキーでのリスト項目の字下げ解除。自分より後ろの兄弟項目も一緒に
        /// 自分の下の入れ子リストへ移してから、1段上の親リストへ昇格させる。</summary>
        /// <param name="a_li">字下げ解除する項目。</param>
        /// <param name="a_parentList">現在の（解除前の）親List。</param>
        public void OutdentListItem(ListItem a_li, List a_parentList)
        {
            m_originalTextTracker.InvalidateForBlock(a_parentList);
            if (!(a_parentList.Parent is ListItem parentLi))
            {
                return; // すでにトップレベル
            }
            if (!(parentLi.Parent is List grandList))
            {
                return;
            }

            // IndentListItemと同じ理由で、構造変更自体はWPF標準の
            // `EditingCommands.DecreaseIndentation`コマンドに任せる。
            bool parentOrderedFlg = a_parentList.MarkerStyle == TextMarkerStyle.Decimal;
            // 後ろに兄弟の項目が無く、項目がもともと子の項目（入れ子のリスト）を持っていた時は、そのリストの番号付き・箇条書きを
            // そのまま残す（字下げ（IndentListItem）を戻した時に、元の見た目に戻るように）
            bool hasTrailingSiblingsFlg = !ReferenceEquals(a_parentList.ListItems.LastListItem, a_li);
            bool hadChildListFlg = 1 < a_li.Blocks.Count && a_li.Blocks.LastBlock is List;

            m_runAsProgrammaticChange(() =>
            {
                EditingCommands.DecreaseIndentation.Execute(null, m_editor);

                // a_li自身がtrailing siblingsをまとめた入れ子Listを持つことになった場合、その
                // MarkerStyle/Tagを復元する。CaretPositionから辿ることで、a_li自身のオブジェクト
                // 参照がコマンド実行後も同一であることに依存しないようにする（IndentListItemと
                // 同じ考え方）。
                if (m_editor.CaretPosition?.Paragraph is Paragraph keptFp &&
                    keptFp.Parent is ListItem keptLi &&
                    keptLi.Blocks.Count > 1 &&
                    keptLi.Blocks.LastBlock is List keptList &&
                    !hasTrailingSiblingsFlg && hadChildListFlg)
                {
                    // もともとの子の項目のリスト：箇条書きの記号だけを、段に合わせ直す
                    keptList.Margin = new Thickness(0);
                    RefreshUnorderedMarkerStyles(keptList);
                    DebugLogger.Log("OutdentListItem: 字下げ解除成功（子の項目のリストはそのまま）");
                }
                else if (m_editor.CaretPosition?.Paragraph is Paragraph fp &&
                    fp.Parent is ListItem li &&
                    li.Blocks.Count > 1 &&
                    li.Blocks.LastBlock is List ownNestedList)
                {
                    ownNestedList.MarkerStyle = parentOrderedFlg
                        ? TextMarkerStyle.Decimal
                        : BlockStyles.UnorderedMarkerStyleForDepth(
                            GetListNestingDepth(ownNestedList), m_uniformMarkerStyleFlg?.Invoke() ?? false);
                    ownNestedList.Tag = parentOrderedFlg ? null : ((a_parentList.Tag as string) ?? "*");
                    // Marginも明示的に0にする（IndentListItem・MarkdownConverter.BuildNestedListと
                    // 同じ理由。既定の下余白を残すと字下げを戻した箇所だけ間隔が不自然に広くなる）。
                    ownNestedList.Margin = new Thickness(0);
                    DebugLogger.Log("OutdentListItem: 字下げ解除成功（trailing siblingsを入れ子化）");
                }
                else
                {
                    DebugLogger.Log("OutdentListItem: DecreaseIndentationコマンドが構造を変更しなかった " +
                        "（字下げ解除失敗の可能性。AcceptsTab修正の効果を要確認）");
                }
            });
        }
    }
}
