using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using OpenWigi.Device.Protocol;
using OpenWigi.Manager.Services;

namespace OpenWigi.Manager;

/// <summary>
/// A tela do aparelho numa janela sem borda, presa a um ponto de um monitor: um "WigiDash no monitor".
/// Mostra o que a fonte dela der (espelho de uma WigiDash, monitor com perfil próprio ou a tela de outro PC), e o
/// clique ou o toque nela vira toque, como se fosse no aparelho. Pode haver várias, uma por <see cref="ScreenWindow"/>.
/// </summary>
/// <remarks>
/// Não rouba o foco: a janela tem <c>WS_EX_NOACTIVATE</c> e responde <c>MA_NOACTIVATE</c> ao clique, então quem
/// estava digitando em outra janela continua nela. Também fica fora da barra de tarefas e do Alt+Tab
/// (<c>WS_EX_TOOLWINDOW</c>). Mover e redimensionar só no modo de edição (Ajustes), para um toque não virar arrasto.
/// O lugar é guardado pelo monitor, não pela área de trabalho: se o monitor sair, a janela some e volta com ele.
/// </remarks>
public sealed class MonitorWindow : Window
{
    private IScreenSource _source;
    private readonly ManagerSettings _settings;
    private readonly Guid _id;
    private readonly MenuItem[] _layerItems;
    private WriteableBitmap _bitmap;
    private readonly Image _image;
    private readonly TextBlock _status;
    private readonly Border _editFrame;
    private readonly Border _ctrlFrame;
    private readonly DispatcherTimer _ctrlWatch;
    private bool _ctrlMode;
    private bool _dragging;
    private IntPtr _hwnd;
    private bool _pressed;
    private bool _editing;
    private MonitorLayer _layer;

    /// <param name="source">O espelho de uma WigiDash (<see cref="AgentScreenSource"/>), o dispositivo próprio da janela (<see cref="LocalDevice"/>) ou a tela de outro PC.</param>
    /// <param name="id">A <see cref="ScreenWindow"/> que esta janela mostra (onde o lugar dela é gravado).</param>
    /// <param name="openRoute">Abre o manager numa página (o "Abrir Conexões" do menu).</param>
    /// <param name="editWidgets">Abre o editor no perfil do dispositivo; null quando os widgets não são deste PC (tela de outro PC).</param>
    public MonitorWindow(IScreenSource source, ManagerSettings settings, Guid id, string name, Action<string> openRoute,
        Action? editWidgets)
    {
        _source = source;
        _settings = settings;
        _id = id;
        _bitmap = new WriteableBitmap(source.Size.Width, source.Size.Height, 96, 96, PixelFormats.Bgr565, null);
        Title = $"OpenWigiDash — {name}";
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/openwigidash.ico"));
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Black;
        Width = source.Size.Width / 2.0;
        Height = source.Size.Height / 2.0;

        // Segurar o dedo não pode virar clique direito, nem o Windows desenhar o círculo do toque: o painel
        // tem o próprio long-press.
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);

        _image = new Image { Source = _bitmap, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);

        _status = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xCB, 0xD3)),
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x12, 0x13, 0x18)),
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        var done = new Button { Content = "Concluir", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 8, 0, 0) };
        done.Click += (_, _) => _settings.EditingScreenWindow = null;
        var hint = new TextBlock
        {
            Text = "Arraste para mover. Puxe as bordas para mudar o tamanho.",
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        var editPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x12, 0x13, 0x18)),
            Margin = new Thickness(12),
        };
        editPanel.Children.Add(hint);
        editPanel.Children.Add(done);
        _editFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x5B, 0x8D, 0xEF)),
            BorderThickness = new Thickness(2),
            Background = Brushes.Transparent,
            Child = editPanel,
            Visibility = Visibility.Collapsed,
        };

        // Com o Ctrl apertado e o mouse em cima: a mesma borda acesa do modo de edição e a cruz de mover no meio, para
        // mostrar que o clique agora arrasta (e a roda muda o tamanho) em vez de tocar.
        var accent = Color.FromRgb(0x5B, 0x8D, 0xEF);
        var cross = new TextBlock
        {
            Text = "\uE7C2",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 40,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var crossHint = new TextBlock
        {
            Text = "Arraste para mover · roda do mouse: tamanho",
            Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xCB, 0xD3)),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var crossPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x12, 0x13, 0x18)),
            Margin = new Thickness(12),
        };
        crossPanel.Children.Add(new Border { Padding = new Thickness(16, 12, 16, 10), Child = new StackPanel { Children = { cross, crossHint } } });
        _ctrlFrame = new Border
        {
            BorderBrush = new SolidColorBrush(accent),
            BorderThickness = new Thickness(3),
            Background = new SolidColorBrush(Color.FromArgb(0x30, accent.R, accent.G, accent.B)),
            Child = crossPanel,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _ctrlWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _ctrlWatch.Tick += (_, _) => UpdateCtrlMode();

        var root = new Grid();
        root.Children.Add(_image);
        root.Children.Add(_status);
        root.Children.Add(_editFrame);
        root.Children.Add(_ctrlFrame);
        root.MouseEnter += (_, _) => { _ctrlWatch.Start(); UpdateCtrlMode(); };
        root.MouseLeave += (_, _) => UpdateCtrlMode();
        Content = root;

        root.MouseLeftButtonDown += OnPress;
        root.MouseMove += (_, e) => { if (_pressed) Touch(TouchContact.Down, e); };
        root.MouseLeftButtonUp += (_, e) =>
        {
            if (!_pressed)
                return;
            _pressed = false;
            root.ReleaseMouseCapture();
            Touch(TouchContact.Up, e);
        };
        root.LostMouseCapture += (_, _) => _pressed = false;

        // Botão direito: os ajustes desta janela sem abrir o manager. O clique direito nunca vira toque.
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = name, IsEnabled = false, FontWeight = FontWeights.SemiBold, Icon = Glyph("\uE7F4") });
        menu.Items.Add(new Separator());
        var move = new MenuItem { Header = "Mover e ajustar", Icon = Glyph("\uE7C2") };
        move.Click += (_, _) => _settings.EditingScreenWindow = _editing ? null : _id;
        menu.Items.Add(move);
        var frame = new MenuItem { Header = "Mostrar borda da janela", Icon = Glyph("\uE737"), IsCheckable = false };
        frame.Click += (_, _) =>
        {
            if (_settings.ScreenWindowOf(_id) is { } window)
                _settings.SaveScreenWindow(window with { Framed = !window.Framed });
        };
        menu.Items.Add(frame);
        var rounded = new MenuItem { Header = "Cantos arredondados", Icon = Glyph("\uE71A"), IsCheckable = false };
        rounded.Click += (_, _) =>
        {
            if (_settings.ScreenWindowOf(_id) is { } window)
                _settings.SaveScreenWindow(window with { Rounded = !window.Rounded });
        };
        menu.Items.Add(rounded);
        var layer = new MenuItem { Header = "Camada", Icon = Glyph("\uE81E") };
        _layerItems =
        [
            LayerItem("Sempre por cima", MonitorLayer.Topmost),
            LayerItem("Como uma janela comum", MonitorLayer.Normal),
            LayerItem("Atrás de todas", MonitorLayer.Bottom),
        ];
        foreach (var item in _layerItems)
            layer.Items.Add(item);
        menu.Items.Add(layer);
        menu.Items.Add(new Separator());
        if (editWidgets is not null)
        {
            var edit = new MenuItem { Header = "Editar widgets", Icon = Glyph("\uE70F") };
            edit.Click += (_, _) => editWidgets();
            menu.Items.Add(edit);
        }
        var connections = new MenuItem { Header = "Abrir Conexões", Icon = Glyph("\uE703") };
        connections.Click += (_, _) => openRoute("/conexoes");
        menu.Items.Add(connections);
        menu.Items.Add(new Separator());
        var close = new MenuItem { Header = "Fechar esta janela", Icon = Glyph("\uE8BB") };
        close.Click += (_, _) =>
        {
            if (_settings.ScreenWindowOf(_id) is { } window)
                _settings.SaveScreenWindow(window with { Enabled = false });
        };
        menu.Items.Add(close);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = "Ctrl + arrastar: mover · Ctrl + roda do mouse: tamanho",
            IsEnabled = false,
            Icon = Glyph("\uE946"),
        });
        menu.Opened += (_, _) =>
        {
            move.Header = _editing ? "Concluir mover e ajustar" : "Mover e ajustar";
            frame.IsChecked = _framed;
            rounded.IsChecked = _rounded;
            foreach (var item in _layerItems)
                item.IsChecked = (MonitorLayer)item.Tag == _layer;
        };
        root.ContextMenu = menu;

        // Ctrl + roda do mouse: muda o tamanho em volta do centro. O lugar só é gravado quando a roda para, porque
        // gravar refaz a grade de um dispositivo virtual.
        _saveSize = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveSize.Tick += (_, _) =>
        {
            _saveSize.Stop();
            SavePlacement();
        };
        root.MouseWheel += OnWheel;

        _source.PixelsChanged += OnPreview;
        _source.Changed += OnStatus;
        Closed += (_, _) =>
        {
            _ctrlWatch.Stop();
            _source.PixelsChanged -= OnPreview;
            _source.Changed -= OnStatus;
        };
        OnPreview();
        OnStatus();
    }

    private readonly DispatcherTimer _saveSize;

    // Ícone do menu na fonte de ícones do Windows 11 (com a do Windows 10 no lugar quando ela não existe).
    private static TextBlock Glyph(string glyph) => new()
    {
        Text = glyph,
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = 14,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // A janela não pega o foco (WS_EX_NOACTIVATE), então o estado do teclado vem direto do Windows, não do WPF.
    private static bool CtrlDown() => (GetAsyncKeyState(VkControl) & 0x8000) != 0;

    // Liga e desliga a borda acesa e a cruz do Ctrl. A janela não tem o foco, então o Ctrl é lido do Windows a cada 60 ms
    // enquanto o mouse está em cima (ou arrastando); fora disso o relógio para.
    private void UpdateCtrlMode()
    {
        var hovering = IsMouseOver || _dragging;
        var on = !_editing && hovering && CtrlDown();
        if (!hovering && !on)
            _ctrlWatch.Stop();
        if (on == _ctrlMode)
            return;
        _ctrlMode = on;
        _ctrlFrame.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _image.Cursor = on || _editing ? Cursors.SizeAll : Cursors.Hand;
        Mouse.UpdateCursor();
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_editing && !CtrlDown())
            return;
        e.Handled = true;
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var rect))
            return;
        var factor = e.Delta > 0 ? 1.05 : 1 / 1.05;
        var width = Math.Max(64, (int)Math.Round(rect.Width * factor));
        // O espelho guarda a proporção da WigiDash; os outros só crescem por igual.
        var height = _source is AgentScreenSource ? (int)Math.Round(width / Ratio) : Math.Max(40, (int)Math.Round(rect.Height * factor));
        var x = rect.Left + (rect.Width - width) / 2;
        var y = rect.Top + (rect.Height - height) / 2;
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate);
        _saveSize.Stop();
        _saveSize.Start();
    }

    private MenuItem LayerItem(string header, MonitorLayer layer)
    {
        var item = new MenuItem { Header = header, Tag = layer, IsCheckable = false };
        item.Click += (_, _) =>
        {
            if (_settings.ScreenWindowOf(_id) is { } window)
                _settings.SaveScreenWindow(window with { Layer = layer });
        };
        return item;
    }

    /// <summary>Põe a janela no lugar guardado e aplica camada e modo de edição. Chame na thread da UI.</summary>
    public void Apply(ScreenWindow options, bool editing)
    {
        EnsureHandle();
        _layer = options.Layer;
        Topmost = _layer == MonitorLayer.Topmost;
        _framed = options.Framed;
        _rounded = options.Rounded;
        SetEditing(editing);
        ApplyCorners();
        Place(options.Placement);
        if (_layer == MonitorLayer.Bottom)
            SetWindowPos(_hwnd, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>Os monitores mudaram (ligou, desligou, mudou a resolução): volta para o lugar guardado.</summary>
    public void Reposition()
    {
        if (_settings.ScreenWindowOf(_id) is { } window)
            Apply(window, _settings.EditingScreenWindow == _id);
    }

    private void Place(MonitorPlacement? placement)
    {
        if (placement is null)
        {
            // Primeira vez: metade do tamanho do aparelho, no canto do monitor principal, já no modo de edição
            // ajuda a pessoa a levar para onde quer.
            if (Monitors.Primary() is { } primary)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var width = (int)(_source.Size.Width / 2 * dpi.DpiScaleX);
                var height = (int)(_source.Size.Height / 2 * dpi.DpiScaleY);
                SetWindowPos(_hwnd, IntPtr.Zero, primary.Work.Left + 48, primary.Work.Top + 48, width, height, SwpNoZOrder | SwpNoActivate);
            }
            ShowOnScreen();
            return;
        }

        if (Monitors.Find(placement.MonitorId) is not { } monitor)
        {
            // O monitor não está ligado: some até ele voltar, em vez de cair no meio de outro monitor.
            Hide();
            return;
        }

        var w = Math.Clamp(placement.Width, 64, monitor.Bounds.Width);
        var h = Math.Clamp(placement.Height, 40, monitor.Bounds.Height);
        var x = monitor.Bounds.Left + Math.Clamp(placement.X, 0, monitor.Bounds.Width - w);
        var y = monitor.Bounds.Top + Math.Clamp(placement.Y, 0, monitor.Bounds.Height - h);
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, SwpNoZOrder | SwpNoActivate);
        ShowOnScreen();
    }

    private void ShowOnScreen()
    {
        if (!IsVisible)
            Show(); // ShowActivated = false: aparece sem tirar o foco de ninguém.
    }

    private void SavePlacement()
    {
        if (_hwnd == IntPtr.Zero || Monitors.Of(_hwnd) is not { } monitor || !GetWindowRect(_hwnd, out var rect))
            return;
        var placement = new MonitorPlacement(monitor.Id, monitor.Name,
            rect.Left - monitor.Bounds.Left, rect.Top - monitor.Bounds.Top, rect.Width, rect.Height);
        if (_settings.ScreenWindowOf(_id) is { } window)
            _settings.SaveScreenWindow(window with { Placement = placement });
    }

    private void SetEditing(bool editing)
    {
        _editing = editing;
        _editFrame.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        _image.Cursor = editing ? Cursors.SizeAll : Cursors.Hand;
        if (_framed)
        {
            // Com a borda do Windows (como a prévia): barra de título para arrastar, bordas para mudar o tamanho e o X.
            ClearValue(WindowChrome.WindowChromeProperty);
            WindowStyle = WindowStyle.SingleBorderWindow;
            return;
        }
        // Sem moldura do Windows: a borda de redimensionar só existe no modo de edição.
        WindowStyle = WindowStyle.None;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(editing ? 8 : 0),
            UseAeroCaptionButtons = false,
        });
    }

    private bool _framed;
    private bool _rounded;
    private bool _closingByApp;

    // Cantos arredondados pelo próprio Windows 11 (DWM), como nas janelas comuns; no Windows 10 não há como, fica reto.
    private void ApplyCorners()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        var preference = _rounded ? DwmCornerRound : DwmCornerDoNotRound;
        _ = DwmSetWindowAttribute(_hwnd, DwmaWindowCornerPreference, ref preference, sizeof(int));
    }

    private const int DwmaWindowCornerPreference = 33;
    private const int DwmCornerDoNotRound = 1;
    private const int DwmCornerRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Fecha a janela de vez (o manager tirou a janela ou está saindo).</summary>
    public void CloseFromApp()
    {
        _closingByApp = true;
        Close();
    }

    // O X da borda faz o mesmo que "Fechar esta janela" no menu: desliga a janela em Conexões, e o manager fecha.
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closingByApp)
        {
            e.Cancel = true;
            if (_settings.ScreenWindowOf(_id) is { } window)
                _settings.SaveScreenWindow(window with { Enabled = false });
        }
        base.OnClosing(e);
    }

    private void EnsureHandle()
    {
        if (_hwnd != IntPtr.Zero)
            return;
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        var style = GetWindowLong(_hwnd, GwlExStyle);
        style = (style | WsExNoActivate | WsExToolWindow) & ~WsExAppWindow;
        SetWindowLong(_hwnd, GwlExStyle, style);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        // No modo de edição, ou com o Ctrl apertado, o clique arrasta a janela em vez de tocar.
        if (_editing || CtrlDown())
        {
            // DragMove entra no laço de mover do Windows, que termina com WM_EXITSIZEMOVE (onde o lugar é gravado).
            _dragging = true;
            try
            {
                DragMove();
            }
            finally
            {
                _dragging = false;
                UpdateCtrlMode();
            }
            return;
        }
        _pressed = true;
        ((UIElement)sender).CaptureMouse();
        Touch(TouchContact.Down, e);
    }

    private void OnPreview()
    {
        if (_source.Pixels is not { } pixels || pixels.Length < _source.Size.Width * _source.Size.Height * 2)
            return;
        var size = _source.Size;
        Dispatcher.BeginInvoke(() =>
        {
            // Painel trocado por um de outro tamanho (ver SetSource): a imagem nova entra só quando chega, sem piscar.
            if (_bitmap.PixelWidth != size.Width || _bitmap.PixelHeight != size.Height)
            {
                _bitmap = new WriteableBitmap(size.Width, size.Height, 96, 96, PixelFormats.Bgr565, null);
                _image.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, size.Width, size.Height), pixels, size.Width * 2, 0);
        });
    }

    /// <summary>
    /// Troca o painel que a janela mostra (o mesmo dispositivo com outro tamanho de grade) sem fechar a janela: a última
    /// imagem fica até a nova chegar. Chame na thread da UI.
    /// </summary>
    public void SetSource(IScreenSource source)
    {
        _source.PixelsChanged -= OnPreview;
        _source.Changed -= OnStatus;
        _source = source;
        _source.PixelsChanged += OnPreview;
        _source.Changed += OnStatus;
        OnPreview();
        OnStatus();
    }

    // Sem a tela (outra sessão, aparelho desligado, sem serviço) a última imagem fica, com o motivo por cima.
    private void OnStatus() => Dispatcher.BeginInvoke(() =>
    {
        var owner = _source.Live;
        _status.Text = _source.Reason;
        _status.Visibility = owner ? Visibility.Collapsed : Visibility.Visible;
    });

    // Mesma conta da prévia: a imagem fica centralizada com Stretch.Uniform.
    private void Touch(TouchContact contact, MouseEventArgs e)
    {
        if (_editing)
            return;
        var point = e.GetPosition(_image);
        var size = _source.Size;
        var scale = Math.Min(_image.ActualWidth / size.Width, _image.ActualHeight / size.Height);
        if (scale <= 0)
            return;
        var offsetX = (_image.ActualWidth - size.Width * scale) / 2;
        var offsetY = (_image.ActualHeight - size.Height * scale) / 2;
        var x = Math.Clamp((int)((point.X - offsetX) / scale), 0, size.Width - 1);
        var y = Math.Clamp((int)((point.Y - offsetY) / scale), 0, size.Height - 1);
        _ = _source.TouchAsync(contact, x, y);
    }

    private double Ratio => (double)_source.Size.Width / _source.Size.Height;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmMouseActivate:
                handled = true;
                return new IntPtr(MaNoActivate);
            case WmWindowPosChanging when _layer == MonitorLayer.Bottom:
            {
                // "Atrás de tudo": qualquer tentativa de subir na pilha volta para o fundo.
                var pos = Marshal.PtrToStructure<WindowPos>(lParam);
                if ((pos.Flags & SwpNoZOrder) == 0)
                {
                    pos.InsertAfter = HwndBottom;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
                break;
            }
            case WmSizing:
                // O espelho guarda a proporção da WigiDash; nos outros modos a janela fica com a forma que a pessoa der.
                if (_source is AgentScreenSource)
                    KeepRatio(wParam, lParam);
                handled = true;
                return new IntPtr(1);
            case WmExitSizeMove:
                SavePlacement();
                break;
        }
        return IntPtr.Zero;
    }

    // Redimensionar mantém a proporção da tela do aparelho: a borda puxada manda, a outra dimensão acompanha.
    private void KeepRatio(IntPtr wParam, IntPtr lParam)
    {
        var rect = Marshal.PtrToStructure<Monitors.Rect>(lParam);
        var edge = wParam.ToInt32();
        double width = rect.Width, height = rect.Height;
        if (edge is WmszTop or WmszBottom)
            width = height * Ratio;
        else
            height = width / Ratio;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (edge is WmszLeft or WmszTopLeft or WmszBottomLeft)
            rect.Left = rect.Right - w;
        else
            rect.Right = rect.Left + w;
        if (edge is WmszTop or WmszTopLeft or WmszTopRight)
            rect.Top = rect.Bottom - h;
        else
            rect.Bottom = rect.Top + h;
        Marshal.StructureToPtr(rect, lParam, false);
    }

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExAppWindow = 0x00040000;
    private const int WsExNoActivate = 0x08000000;
    private const int WmWindowPosChanging = 0x0046;
    private const int WmMouseActivate = 0x0021;
    private const int WmSizing = 0x0214;
    private const int WmExitSizeMove = 0x0232;
    private const int MaNoActivate = 3;
    private const int WmszLeft = 1, WmszTop = 3, WmszTopLeft = 4, WmszTopRight = 5, WmszBottom = 6, WmszBottomLeft = 7;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd;
        public IntPtr InsertAfter;
        public int X, Y, Cx, Cy;
        public uint Flags;
    }

    private const int VkControl = 0x11;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Monitors.Rect rect);
}
