// ResizeSettingsDialog.xaml.cs
//
// mde (Markdown インラインエディタ) の一部。
// メニュー「表示」→「ウィンドウの大きさを変える時の設定…」のダイアログ。ウィンドウの縁をドラッグしている間は中身を
// 止める「大きな文書」の、表の数・行数を入力する（MainWindow.WindowSizeMoveHook）。

using System.Windows;

namespace mde.dialog
{
    /// <summary>「大きな文書」とする表の数・行数を入力するダイアログ。</summary>
    public partial class ResizeSettingsDialog : Window
    {
        /// <summary>入力できる数の上限。</summary>
        private const int MAX_COUNT = 1000000;

        /// <summary>OK で閉じた時の、表の数（1 以上）。</summary>
        public int TableCount { get; private set; }

        /// <summary>OK で閉じた時の、行数（1 以上）。</summary>
        public int LineCount { get; private set; }

        /// <summary>今の値を入れてダイアログを作る。</summary>
        /// <param name="a_tableCount">今の表の数。</param>
        /// <param name="a_lineCount">今の行数。</param>
        public ResizeSettingsDialog(int a_tableCount, int a_lineCount)
        {
            InitializeComponent();
            TableCount = a_tableCount;
            LineCount = a_lineCount;
            m_tableCountBox.Text = a_tableCount.ToString();
            m_lineCountBox.Text = a_lineCount.ToString();
            m_tableCountBox.Focus();
            m_tableCountBox.SelectAll();
        }

        /// <summary>入力された数を確かめて（数でなければ今の値のまま、1 未満は 1、上限を超えたら上限）、OK で閉じる。</summary>
        /// <param name="a_sender">OK のボタン。</param>
        /// <param name="a_args">イベントの引数。</param>
        private void OkClick(object a_sender, RoutedEventArgs a_args)
        {
            TableCount = ParseCount(m_tableCountBox.Text, TableCount);
            LineCount = ParseCount(m_lineCountBox.Text, LineCount);
            DialogResult = true;
        }

        /// <summary>入力欄を既定の数に戻す（OK を押すまでは反映しない）。</summary>
        /// <param name="a_sender">既定に戻すのボタン。</param>
        /// <param name="a_args">イベントの引数。</param>
        private void ResetClick(object a_sender, RoutedEventArgs a_args)
        {
            m_tableCountBox.Text = MainWindow.DEFAULT_RESIZE_DEFER_TABLE_COUNT.ToString();
            m_lineCountBox.Text = MainWindow.DEFAULT_RESIZE_DEFER_LINE_COUNT.ToString();
        }

        /// <summary>何も変えずに閉じる。</summary>
        /// <param name="a_sender">キャンセルのボタン。</param>
        /// <param name="a_args">イベントの引数。</param>
        private void CancelClick(object a_sender, RoutedEventArgs a_args)
        {
            DialogResult = false;
        }

        /// <summary>入力された文字を数にする。</summary>
        /// <param name="a_text">入力された文字。</param>
        /// <param name="a_current">数でなかった時に使う、今の値。</param>
        /// <returns>1 以上、MAX_COUNT 以下の数。</returns>
        private static int ParseCount(string a_text, int a_current)
        {
            if (!int.TryParse(a_text?.Trim(), out int value))
            {
                value = a_current;
            }
            if (value < 1)
            {
                value = 1;
            }
            if (value > MAX_COUNT)
            {
                value = MAX_COUNT;
            }
            return value;
        }
    }
}
