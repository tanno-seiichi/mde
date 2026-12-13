// BusyIndicator.cs
//
// mde (Markdown インラインエディタ) の一部。
// 時間のかかる表示の更新（大きな文書で、ウィンドウの大きさに中身を合わせ直す等）の間、編集ペインの上に、回る矢印
// （くるくる回る輪）を表示する。

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace mde.common
{
    /// <summary>
    /// 時間のかかる表示の更新の間、回る輪を表示する小さなウィンドウ。
    /// <para>
    /// 表示の更新（WPF のレイアウト）は、画面の処理（UI のスレッド）を止めてしまうため、同じスレッドのウィンドウに回る輪を
    /// 置いても、更新が終わるまで止まったままになる。そこで、回る輪は、専用のスレッド（自分の Dispatcher を持つ）で動く、
    /// 枠の無い透明なウィンドウに表示する。メインのウィンドウを持ち主（owner）にすると、表示する時に、止まっている
    /// メインのウィンドウの処理を待つことがあるため、持ち主にはせず、いちばん手前（Topmost）に表示する（表示するのは更新の
    /// 間だけ）。マウスのクリックは素通しし、キーボードの入力先にもならない。
    /// </para>
    /// <para>
    /// すぐに表示できるよう、時間のかかる更新が起きそうになった時（大きな文書でウィンドウの縁のドラッグを始めた時）に
    /// Prepare で前もってウィンドウを作り、見えない状態で表示しておく。Show は、位置を合わせて見えるようにするだけ。
    /// メインのウィンドウごとに1つ作り、ウィンドウを閉じる時に Dispose する。
    /// </para>
    /// </summary>
    public sealed class BusyIndicator : IDisposable
    {
        /// <summary>回る輪を置く四角の大きさ（論理単位。DIP）。</summary>
        private const double BOX_SIZE = 56;

        /// <summary>輪が1回転する時間（ms）。</summary>
        private const int ROTATION_MS = 900;

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr a_hwnd, int a_index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr a_hwnd, int a_index, IntPtr a_value);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr a_hwnd, IntPtr a_insertAfter, int a_x, int a_y, int a_cx, int a_cy, uint a_flags);

        /// <summary>回る輪のスレッドの Dispatcher（まだ作っていなければ null）。</summary>
        private Dispatcher m_dispatcher;

        /// <summary>回る輪のウィンドウ（回る輪のスレッドだけで触る）。</summary>
        private Window m_window;

        /// <summary>輪を回すアニメーション（回る輪のスレッドだけで触る）。</summary>
        private Storyboard m_storyboard;

        /// <summary>Dispose したか。</summary>
        private bool m_disposedFlg;

        /// <summary>画面の外の位置（前もって表示しておく時の位置）。</summary>
        private const int OFFSCREEN_POS = -32000;

        /// <summary>
        /// 回る輪のスレッドとウィンドウを、前もって作っておく（表示はしない。メインのスレッドから呼ぶ。すぐに戻る）。
        /// 最大化・元に戻す等、前触れなく時間のかかる更新が始まる時にも、すぐに表示できるようにするため（MainWindow の
        /// 起動後、手が空いた時に呼ぶ）。
        /// </summary>
        public void Warm()
        {
            if (m_disposedFlg)
            {
                return;
            }
            EnsureThread().BeginInvoke(new Action(() =>
            {
                Window window = EnsureWindow();
                if (window.IsVisible)
                {
                    return;
                }
                // 一度、見えない状態（透明・画面の外）で表示して、描画の準備も済ませてから隠す（表示し終えるまでの間に
                // Prepare・Show が呼ばれた時は、隠さない）
                m_warmingFlg = true;
                window.Opacity = 0;
                window.Show();
                SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, OFFSCREEN_POS, OFFSCREEN_POS, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (m_warmingFlg)
                    {
                        m_warmingFlg = false;
                        window.Hide();
                    }
                }), DispatcherPriority.ContextIdle);
            }), DispatcherPriority.Background);
        }

        /// <summary>Warm で見えない状態で表示している途中か（回る輪のスレッドだけで使う。Prepare・Show で false にする）。</summary>
        private bool m_warmingFlg;

        /// <summary>
        /// 前もって回る輪のウィンドウを作り、見えない状態（透明・画面の外）で表示しておく（メインのスレッドから呼ぶ。すぐに
        /// 戻る）。この後の Show で、すぐに見えるようにするため。
        /// </summary>
        public void Prepare()
        {
            if (m_disposedFlg)
            {
                return;
            }
            EnsureThread().BeginInvoke(new Action(() =>
            {
                m_warmingFlg = false;
                Window window = EnsureWindow();
                if (!window.IsVisible)
                {
                    window.Opacity = 0;
                    window.Show();
                    SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, OFFSCREEN_POS, OFFSCREEN_POS, 0, 0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }));
        }

        /// <summary>
        /// 回る輪を表示する（メインのスレッドから呼ぶ。すぐに戻る）。位置は画面の座標（物理的なピクセル）で、輪の中心を
        /// 指定する。Prepare していなければ、ここでウィンドウを作る（その分、表示が遅れる）。
        /// </summary>
        /// <param name="a_centerPx">輪の中心（画面の座標。物理的なピクセル）。</param>
        /// <param name="a_dpiScale">メインのウィンドウの拡大率（論理単位 → ピクセル）。</param>
        public void Show(Point a_centerPx, double a_dpiScale)
        {
            if (m_disposedFlg)
            {
                return;
            }
            int sizePx = (int)Math.Round(BOX_SIZE * a_dpiScale);
            int x = (int)Math.Round(a_centerPx.X) - sizePx / 2;
            int y = (int)Math.Round(a_centerPx.Y) - sizePx / 2;
            // ほかの処理より先に行う（Send）
            EnsureThread().BeginInvoke(new Action(() =>
            {
                m_warmingFlg = false;
                Window window = EnsureWindow();
                if (!window.IsVisible)
                {
                    window.Show();
                }
                // 位置は、物理的なピクセルで直接指定する（メインのウィンドウと、このウィンドウで、拡大率の扱いが違っても
                // ずれないように）
                SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                window.Opacity = 1;
                m_storyboard.Begin(window, true);
            }), DispatcherPriority.Send);
        }

        /// <summary>回る輪を隠す（メインのスレッドから呼ぶ。すぐに戻る）。</summary>
        /// <param name="a_keepReadyFlg">true なら、次の Show ですぐに見えるよう、Prepare と同じ見えない状態（透明・画面の外）で
        /// 表示したままにする。false なら、ウィンドウも隠す。</param>
        public void Hide(bool a_keepReadyFlg)
        {
            Dispatcher dispatcher = m_dispatcher;
            if (null == dispatcher)
            {
                return;
            }
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (null == m_window)
                {
                    return;
                }
                m_storyboard.Stop(m_window);
                m_window.Opacity = 0;
                if (a_keepReadyFlg)
                {
                    SetWindowPos(new WindowInteropHelper(m_window).Handle, IntPtr.Zero, OFFSCREEN_POS, OFFSCREEN_POS, 0, 0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                else
                {
                    m_window.Hide();
                }
            }));
        }

        /// <summary>回る輪のウィンドウを閉じ、スレッドを終える。</summary>
        public void Dispose()
        {
            if (m_disposedFlg)
            {
                return;
            }
            m_disposedFlg = true;
            Dispatcher dispatcher = m_dispatcher;
            m_dispatcher = null;
            dispatcher?.BeginInvokeShutdown(DispatcherPriority.Normal);
        }

        /// <summary>回る輪のスレッドを作る（作ってあれば何もしない）。</summary>
        /// <returns>回る輪のスレッドの Dispatcher。</returns>
        private Dispatcher EnsureThread()
        {
            if (null != m_dispatcher)
            {
                return m_dispatcher;
            }
            using var ready = new ManualResetEventSlim(false);
            Dispatcher created = null;
            var thread = new Thread(() =>
            {
                created = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "BusyIndicator",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
            m_dispatcher = created;
            return m_dispatcher;
        }

        /// <summary>回る輪のウィンドウを作る（回る輪のスレッドで呼ぶ。作ってあれば、それを返す）。</summary>
        /// <returns>回る輪のウィンドウ。</returns>
        private Window EnsureWindow()
        {
            if (null != m_window)
            {
                return m_window;
            }
            // 輪：円の線の 3/4 だけを描き、残りを空ける（StrokeDashArray は線の太さを単位にした長さ）
            const double ringSize = 30;
            const double thickness = 4;
            double circumference = Math.PI * (ringSize - thickness) / thickness;
            var ring = new Ellipse
            {
                Width = ringSize,
                Height = ringSize,
                Stroke = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4)),
                StrokeThickness = thickness,
                StrokeDashArray = new DoubleCollection { circumference * 0.75, circumference * 0.25 },
                StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var box = new Border
            {
                Width = BOX_SIZE,
                Height = BOX_SIZE,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(1),
                Child = ring,
            };
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                Focusable = false,
                IsHitTestVisible = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = box,
            };
            // マウスのクリックを素通しし（WS_EX_TRANSPARENT）、選ばれる（アクティブになる）ことも、Alt+Tab に出ることもない
            // ようにする
            window.SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                style |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
            };
            var rotation = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(ROTATION_MS)))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(rotation, ring);
            Storyboard.SetTargetProperty(rotation, new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            m_storyboard = new Storyboard();
            m_storyboard.Children.Add(rotation);
            m_window = window;
            return window;
        }
    }
}
