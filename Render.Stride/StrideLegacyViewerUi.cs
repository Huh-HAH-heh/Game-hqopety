using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Input;
using Stride.Rendering.UI;
using Stride.UI;
using Stride.UI.Controls;
using Stride.UI.Panels;

namespace RimClone.Render.Stride;

/// <summary>
/// Stride UI adapter that restores the old Raylib viewer's HUD, Escape menu,
/// sectioned settings panel and Tab side panel. Input semantics stay with the old viewer.
/// </summary>
public sealed class StrideLegacyViewerUi : SyncScript
{
    private static readonly string[] Sections =
    {
        "ЭКРАН И ГРАФИКА",
        "КАМЕРА И УПРАВЛЕНИЕ",
        "РЕЛЬЕФ И СРЕЗЫ",
        "ЦВЕТА ОКРУЖЕНИЯ",
        "ИНТЕРФЕЙС",
        "ПРОИЗВОДИТЕЛЬНОСТЬ"
    };

    public StrideViewerSettings Settings = null!;
    public StrideOrbitCameraController Camera = null!;

    private UIComponent _component = null!;
    private SpriteFont _font = null!;
    private Canvas _root = null!;
    private TextBlock? _hudText;
    private TextBlock? _menuText;
    private int _menuPage; // 0 closed, 1 main, 2 settings
    private int _selectedSection = 1;
    private bool _layerPanelOpen;
    private bool _uiDirty = true;
    private double _lastHudRefresh;
    private double _totalElapsed;
    private float _fps;

    public bool IsMenuOpen => _menuPage != 0;
    public bool IsPointerOverLayerPanel { get; private set; }

    public override void Start()
    {
        _component = Entity.Get<UIComponent>();
        _font = Game.Content.Load<SpriteFont>("/Stride.Engine/StrideDefaultFont");
        RefreshLayout();
    }

    public override void Update()
    {
        bool changed = false;

        if (Input.IsKeyPressed(Keys.Escape))
        {
            _menuPage = _menuPage switch
            {
                0 => 1,
                1 => 0,
                _ => 1
            };
            Camera.ReleaseMouse();
            changed = true;
        }

        if (!IsMenuOpen && Input.IsKeyPressed(Keys.Tab))
        {
            _layerPanelOpen = !_layerPanelOpen;
            changed = true;
        }

        Vector2 mouse = Input.AbsoluteMousePosition;
        int width = Math.Max(1, Game.Window.ClientBounds.Width);
        int height = Math.Max(1, Game.Window.ClientBounds.Height);

        IsPointerOverLayerPanel = !IsMenuOpen && _layerPanelOpen &&
            mouse.X >= width - 256f && mouse.X <= width &&
            mouse.Y >= 8f && mouse.Y <= 370f;

        if (IsMenuOpen && Input.IsMouseButtonPressed(MouseButton.Left))
        {
            HandleMenuClick(mouse, width, height);
            changed = true;
        }

        if (changed)
            RefreshLayout();

        double delta = Game.UpdateTime.Elapsed.TotalSeconds;
        _totalElapsed += delta;
        if (delta > 0.0001d)
            _fps = (float)(1d / delta);
        double now = _totalElapsed;

        if (now - _lastHudRefresh >= 0.10d)
        {
            _lastHudRefresh = now;
            UpdateHudText();
        }
    }

    private void HandleMenuClick(Vector2 mouse, int width, int height)
    {
        if (_menuPage == 1)
        {
            float x = (width - 460f) * 0.5f;
            float y = (height - 340f) * 0.5f;
            if (Hit(mouse, x + 24f, y + 100f, 412f, 48f))
                _menuPage = 0;
            else if (Hit(mouse, x + 24f, y + 158f, 412f, 48f))
                _menuPage = 2;
            else if (Hit(mouse, x + 24f, y + 216f, 412f, 48f))
                ((Game)Game).Exit();
            return;
        }

        float panelWidth = Math.Min(1080f, width - 32f);
        float panelHeight = Math.Min(780f, height - 32f);
        float panelX = (width - panelWidth) * 0.5f;
        float panelY = (height - panelHeight) * 0.5f;

        if (Hit(mouse, panelX + panelWidth - 54f, panelY + 12f, 40f, 40f) ||
            Hit(mouse, panelX + 14f, panelY + panelHeight - 58f, 150f, 42f))
        {
            _menuPage = 1;
            Settings.Save();
            return;
        }

        for (int i = 0; i < Sections.Length; i++)
        {
            float y = panelY + 122f + i * 58f;
            if (!Hit(mouse, panelX + 18f, y, 276f, 48f))
                continue;
            _selectedSection = i;
            return;
        }

        float rightX = panelX + 320f;
        float rightY = panelY + 140f;
        if (_selectedSection == 1)
        {
            if (Hit(mouse, rightX, rightY, 650f, 48f))
            {
                Settings.CameraMode = (StrideCameraMode)(((int)Settings.CameraMode + 1) % 3);
            }
            else if (Hit(mouse, rightX, rightY + 62f, 650f, 48f))
            {
                Settings.CameraMoveSpeed = NextSpeed(Settings.CameraMoveSpeed);
            }
            else if (Hit(mouse, rightX, rightY + 124f, 650f, 48f))
            {
                Settings.CameraRotationSpeed = NextSpeed(Settings.CameraRotationSpeed);
            }
            else if (Hit(mouse, rightX, rightY + 186f, 650f, 48f))
            {
                Settings.CameraPanSpeed = NextSpeed(Settings.CameraPanSpeed);
            }
            else if (Hit(mouse, rightX, rightY + 248f, 650f, 48f))
            {
                Settings.CameraZoomSpeed = NextSpeed(Settings.CameraZoomSpeed);
            }
            else if (Hit(mouse, rightX, rightY + 310f, 650f, 48f))
            {
                Camera.ResetTopDownView();
            }
            else if (Hit(mouse, rightX, rightY + 372f, 315f, 48f))
            {
                Camera.FocusLowerTunnel();
            }
            else if (Hit(mouse, rightX + 335f, rightY + 372f, 315f, 48f))
            {
                Camera.FocusUpperPassage();
            }
        }
        else if (_selectedSection == 3)
        {
            // Color is retained in the shared viewer profile and applied when
            // the static page meshes are next generated.
            if (Hit(mouse, rightX, rightY + 62f, 650f, 48f))
                CycleRockColor();
        }
        else if (_selectedSection == 4)
        {
            if (Hit(mouse, rightX, rightY, 650f, 48f))
                Settings.ShowHud = !Settings.ShowHud;
            else if (Hit(mouse, rightX, rightY + 62f, 650f, 48f))
                Settings.ShowControls = !Settings.ShowControls;
            else if (Hit(mouse, rightX, rightY + 124f, 650f, 48f))
                Settings.ShowPerformanceStats = !Settings.ShowPerformanceStats;
            else if (Hit(mouse, rightX, rightY + 186f, 650f, 48f))
                Settings.ShowCaveCoordinates = !Settings.ShowCaveCoordinates;
        }
        else if (_selectedSection == 5)
        {
            if (Hit(mouse, rightX, rightY, 650f, 48f))
            {
                int[] rates = { 30, 45, 60, 90, 120, 144, 165, 240, 0 };
                int index = Array.IndexOf(rates, Settings.TargetFps);
                Settings.TargetFps = rates[(index + 1 + rates.Length) % rates.Length];
            }
            else if (Hit(mouse, rightX, rightY + 62f, 650f, 48f))
            {
                Settings.RenderDistanceMeters = Settings.RenderDistanceMeters >= 18000f
                    ? 500f
                    : Math.Min(18000f, Settings.RenderDistanceMeters * 1.5f);
            }
        }

        Settings.Save();
    }

    private static float NextSpeed(float value)
    {
        float[] values = { 0.25f, 0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f, 3f, 4f };
        int index = Array.IndexOf(values, value);
        return values[(index + 1 + values.Length) % values.Length];
    }

    private void CycleRockColor()
    {
        (int R, int G, int B)[] colors =
        {
            (92, 96, 103), (116, 104, 86), (82, 112, 136), (138, 139, 132)
        };
        int index = Array.FindIndex(colors, c =>
            c.R == Settings.Palette.BaseRock.R &&
            c.G == Settings.Palette.BaseRock.G &&
            c.B == Settings.Palette.BaseRock.B);
        var next = colors[(index + 1 + colors.Length) % colors.Length];
        Settings.Palette.BaseRock.R = next.R;
        Settings.Palette.BaseRock.G = next.G;
        Settings.Palette.BaseRock.B = next.B;
    }

    private void RefreshLayout()
    {
        int width = Math.Max(1, Game.Window.ClientBounds.Width);
        int height = Math.Max(1, Game.Window.ClientBounds.Height);
        _root = new Canvas { Width = width, Height = height };

        if (Settings.ShowHud)
            BuildHud(width);

        if (_layerPanelOpen && !IsMenuOpen)
            BuildLayerPanel(width);

        if (IsMenuOpen)
        {
            AddBox(_root, 0, 0, width, height, new Color(0, 0, 0, 184));
            if (_menuPage == 1)
                BuildMainMenu(width, height);
            else
                BuildSettingsMenu(width, height);
        }

        _component.Page = new UIPage { RootElement = _root };
        _uiDirty = false;
    }

    private void BuildHud(int width)
    {
        float panelWidth = Math.Min(980f, Math.Max(300f, width - 24f));
        Canvas panel = AddBox(_root, 12f, 12f, panelWidth, 210f,
            new Color(8, 12, 18, 224));
        AddBox(panel, 0, 0, 3, 210, new Color(75, 92, 112, 235));
        _hudText = AddText(panel, HudText(), 16, 10, panelWidth - 30f, 192f,
            16f, new Color(232, 236, 242, 255));
    }

    private string HudText()
    {
        List<string> lines = new(10)
        {
            "RIMCLONE / VOXEL TERRAIN",
        };

        if (Settings.ShowPerformanceStats)
        {
            lines.Add($"FPS {_fps:0}   FRAME {Game.UpdateTime.Elapsed.TotalMilliseconds:0.00} ms");
            lines.Add("STRIDE RENDERER | SURFACE NETS | STORAGE 0.1 m | MESH STEP 0.4 m");
            lines.Add("CAMERA " + Settings.CameraMode.ToString().ToUpperInvariant() +
                $" | MOVE {Camera.CurrentMovementSpeedMetersPerSecond:0} m/s | RANGE {Settings.RenderDistanceMeters:0} m");
        }

        if (Settings.ShowControls)
        {
            lines.Add("WASD move | Shift+RMB orbit | MMB pan | Shift+MMB speed | Wheel zoom | T top-down");
            lines.Add("ESC menu | TAB layers | Shift+WASD faster travel");
        }

        if (Settings.ShowCaveCoordinates)
        {
            lines.Add("LOWER CAVE / UPPER PASSAGE: camera and section controls remain in the viewer UI");
        }

        return string.Join("\n", lines);
    }

    private void UpdateHudText()
    {
        if (_hudText != null)
            _hudText.Text = HudText();
    }

    private void BuildMainMenu(int width, int height)
    {
        const float w = 460f;
        const float h = 340f;
        float x = (width - w) * 0.5f;
        float y = (height - h) * 0.5f;
        Canvas panel = AddBox(_root, x, y, w, h, new Color(8, 12, 18, 248));
        AddText(panel, "RIMCLONE", 24, 18, 412, 50, 25f, new Color(232, 236, 242, 255));
        AddButton(panel, "ПРОДОЛЖИТЬ", 24, 100, 412, 48);
        AddButton(panel, "НАСТРОЙКИ", 24, 158, 412, 48);
        AddButton(panel, "ВЫХОД", 24, 216, 412, 48);
        AddText(panel, "ESC — закрыть меню", 24, 288, 412, 28, 14f, new Color(166, 176, 188, 255));
    }

    private void BuildSettingsMenu(int width, int height)
    {
        float panelWidth = Math.Min(1080f, width - 32f);
        float panelHeight = Math.Min(780f, height - 32f);
        float x = (width - panelWidth) * 0.5f;
        float y = (height - panelHeight) * 0.5f;
        Canvas panel = AddBox(_root, x, y, panelWidth, panelHeight, new Color(8, 12, 18, 250));
        AddText(panel, "НАСТРОЙКИ", 22, 18, panelWidth - 100, 54, 24f, new Color(232, 236, 242, 255));
        AddButton(panel, "×", panelWidth - 56, 12, 40, 40);
        AddText(panel, "Разделы", 18, 84, 276, 28, 15f, new Color(166, 176, 188, 255));

        for (int i = 0; i < Sections.Length; i++)
        {
            float rowY = 122f + i * 58f;
            Color color = i == _selectedSection
                ? new Color(43, 58, 74, 245)
                : new Color(22, 29, 38, 235);
            Canvas row = AddBox(panel, 18, rowY, 276, 48, color);
            AddText(row, Sections[i], 10, 8, 256, 32, 13f, new Color(224, 230, 238, 255));
        }

        float rx = 320f;
        AddText(panel, SettingsDescription(), rx, 84, panelWidth - rx - 24, 42,
            14f, new Color(166, 176, 188, 255));
        BuildSettingsRows(panel, rx, 140f);
        AddButton(panel, "НАЗАД", 18, panelHeight - 58f, 150, 42);
        AddText(panel, "Настройки сохраняются в raylib-viewer-settings.json",
            330, panelHeight - 52f, panelWidth - 350, 32, 12f,
            new Color(132, 143, 157, 255));
    }

    private string SettingsDescription() => _selectedSection switch
    {
        0 => "Окно, разрешение и качество сглаживания",
        1 => "Режим обзора и скорость перемещения камеры",
        2 => "Тоннели, срезы и геологическая штриховка",
        3 => "Единый цвет рельефа и освещение",
        4 => "Информационные панели и подсказки",
        _ => "Частота кадров и дистанция отрисовки"
    };

    private void BuildSettingsRows(Canvas panel, float x, float y)
    {
        switch (_selectedSection)
        {
            case 0:
                AddText(panel, $"VSync в профиле: {(Settings.VSync ? "ВКЛ" : "ВЫКЛ")}", x, y, 650, 42, 15f, Color.White);
                AddText(panel, $"MSAA 4x в профиле: {(Settings.Msaa4x ? "ВКЛ" : "ВЫКЛ")}", x, y + 52, 650, 42, 15f, Color.White);
                AddText(panel, "Управление swap chain и сглаживанием пока остаётся за Stride GraphicsDevice.", x, y + 112, 650, 72, 14f, new Color(190, 198, 208, 255));
                break;
            case 1:
                AddButton(panel, $"Режим камеры: {Settings.CameraMode}", x, y, 650, 48);
                AddButton(panel, $"Скорость движения: {Settings.CameraMoveSpeed:0.00}x", x, y + 62, 650, 48);
                AddButton(panel, $"Скорость вращения: {Settings.CameraRotationSpeed:0.00}x", x, y + 124, 650, 48);
                AddButton(panel, $"Скорость панорамирования: {Settings.CameraPanSpeed:0.00}x", x, y + 186, 650, 48);
                AddButton(panel, $"Скорость приближения: {Settings.CameraZoomSpeed:0.00}x", x, y + 248, 650, 48);
                AddText(panel, "Shift+ПКМ — вращение | СКМ — панорамирование", x, y + 312, 650, 48, 14f, Color.White);
                break;
            case 2:
                AddText(panel, "Горизонтальный срез и построение крышки ещё не перенесены.", x, y, 650, 54, 16f, new Color(226, 190, 120, 255));
                AddText(panel, "Это только состояние интерфейса: геометрия и поле Core не меняются.", x, y + 66, 650, 64, 14f, Color.White);
                break;
            case 3:
                AddText(panel, "Штриховка применяется к крышке среза; её Stride-вариант ещё не подключён.", x, y, 650, 60, 14f, Color.White);
                AddButton(panel, $"Цвет поверхности (после перезапуска): {Settings.Palette.BaseRock.R}, {Settings.Palette.BaseRock.G}, {Settings.Palette.BaseRock.B}", x, y + 72, 650, 48);
                break;
            case 4:
                AddButton(panel, $"HUD: {(Settings.ShowHud ? "ВКЛ" : "ВЫКЛ")}", x, y, 650, 48);
                AddButton(panel, $"Подсказки: {(Settings.ShowControls ? "ВКЛ" : "ВЫКЛ")}", x, y + 62, 650, 48);
                AddButton(panel, $"Статистика: {(Settings.ShowPerformanceStats ? "ВКЛ" : "ВЫКЛ")}", x, y + 124, 650, 48);
                AddButton(panel, $"Координаты пещер: {(Settings.ShowCaveCoordinates ? "ВКЛ" : "ВЫКЛ")}", x, y + 186, 650, 48);
                break;
            case 5:
                AddText(panel, $"Целевой FPS в профиле: {(Settings.TargetFps == 0 ? "без лимита" : Settings.TargetFps)}", x, y, 650, 42, 14f, Color.White);
                AddText(panel, $"Дистанция в профиле: {Settings.RenderDistanceMeters:0} м", x, y + 52, 650, 42, 14f, Color.White);
                AddText(panel, "Лимит FPS и дистанционное отсечение Stride ещё не связаны с этими настройками.", x, y + 112, 650, 72, 14f, new Color(190, 198, 208, 255));
                break;
        }
    }

    private void BuildLayerPanel(int width)
    {
        float x = Math.Max(8f, width - 248f);
        Canvas panel = AddBox(_root, x, 12f, 232f, 326f, new Color(8, 12, 18, 224));
        AddText(panel, "ГОРИЗОНТАЛЬНЫЙ СРЕЗ", 14, 14, 204, 32, 13f, Color.White);
        AddText(panel, "СЕЧЕНИЕ НЕДОСТУПНО\nв текущей сборке Stride.\n\nПоле и сохранения не меняются.",
            14, 62, 204, 150, 15f, new Color(190, 198, 208, 255));
        AddButton(panel, "TAB — скрыть панель", 12, 270, 208, 40);
    }

    private Canvas AddBox(Canvas parent, float x, float y, float w, float h, Color color)
    {
        Canvas box = new()
        {
            Width = w,
            Height = h,
            BackgroundColor = color
        };
        box.DependencyProperties.Set(Canvas.AbsolutePositionPropertyKey, new Vector3(x, y, 0));
        parent.Children.Add(box);
        return box;
    }

    private void AddButton(Canvas parent, string text, float x, float y, float w, float h)
    {
        Canvas button = AddBox(parent, x, y, w, h, new Color(22, 29, 38, 245));
        AddText(button, text, 10, 9, w - 20, h - 14, 15f, new Color(224, 230, 238, 255));
    }

    private TextBlock AddText(
        Canvas parent, string text, float x, float y, float width, float height,
        float size, Color color)
    {
        TextBlock block = new()
        {
            Text = text,
            Font = _font,
            TextSize = size,
            TextColor = color,
            OutlineColor = Color.Black,
            OutlineThickness = 0.8f,
            Width = width,
            Height = height,
            WrapText = true
        };
        block.DependencyProperties.Set(Canvas.AbsolutePositionPropertyKey, new Vector3(x, y, 0));
        parent.Children.Add(block);
        return block;
    }

    private static bool Hit(Vector2 mouse, float x, float y, float width, float height) =>
        mouse.X >= x && mouse.Y >= y && mouse.X <= x + width && mouse.Y <= y + height;
}
