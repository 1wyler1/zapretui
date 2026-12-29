using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ZapretUI;

public partial class MainWindow
{
    private sealed record Lesson(FrameworkElement Target, string Title, string Body, string Tip = "",
        FrameworkElement? AiPage = null);
    private sealed record Chapter(string Name, string Icon, string Summary, RightTab Tab, Lesson[] Steps);
    private Chapter[] _chapters = [];
    private int _chapter, _step;
    private bool _guideHadDnsPicker;
    private bool _fullTour;
    private FrameworkElement? _focusTarget;
    private FrameworkElement? _savedAiPage;
    private RadioButton? _savedSection;
    private IInputElement? _savedFocus;
    private Rect _lastSpot;
    private Size _lastLayer;

    private Chapter[] BuildChapters()
    {
        bool haveFeeds = FeedPicker.Visibility == Visibility.Visible;
        return
        [
            new(UiText.Get("Быстрый старт"), "\uE768", UiText.Get("Подобрать стратегию"), RightTab.Home,
            [
                new(HomeBenchmark, UiText.Get("Начните с проверки"),
                    UiText.Get("Закройте инструкцию и нажмите «Проверка стратегий» на главной. Приложение подберёт вариант для вашей сети."),
                    UiText.Get("Пока идёт проверка, связь может прерываться.")),
                new(StrategyList, UiText.Get("Дождитесь результата"),
                    UiText.Get("Adaptive выбирает лучший вариант для каждого пункта. Одна стратегия может подойти сразу нескольким сервисам. Нажмите «Подобрать и включить» или выберите сохранённый профиль по названию."),
                    UiText.Get("5/5 — ответили YouTube, Discord и X, загрузились превью YT и картинка из Discord. Проверьте видео и звонки отдельно.")),
                new(HeroPanel, UiText.Get("Откройте сайт"),
                    UiText.Get("Когда на главной появится «Подключено», обновите страницу сайта."),
                    UiText.Get("В следующий раз достаточно нажать «Подключить»."))
            ]),
            new("VPN", "AiIcon", UiText.Get("Серверы и режимы VPN"), RightTab.Ai,
            [
                new(_rows.Length == 0 ? ServerRow : AiServerTools, UiText.Get("Добавьте свой VPN"),
                    UiText.Get("Нажмите «Добавить первый сервер». Если сервер уже есть, нажмите «Добавить». Вам понадобится ключ или ссылка на подписку от вашего VPN-сервиса."),
                    UiText.Get("При первом входе нажмите «ОК» после памятки.")),
                new(VpnKey, UiText.Get("Вставьте ключ или ссылку"),
                    UiText.Get("Вставьте данные в это поле и нажмите «Импортировать»."),
                    UiText.Get("Не отправляйте ключ или ссылку другим людям."), AiImport),
                new(ServerRow, UiText.Get("Выберите сервер"),
                    UiText.Get("Откройте список серверов. Найдите страну через поиск или нажмите «По задержке». Выберите сервер и нажмите «Готово».")),
                new(VpnFullMode ? FullModeInfo : SelectiveModeInfo, UiText.Get("Выберите режим VPN"),
                    UiText.Get("В режиме «Выборочно» отметьте сервисы, добавьте группы сайтов или приложения. Полный VPN направляет интернет-трафик всех программ через сервер."),
                    UiText.Get("Нажмите «Подключить». Списки сохраняются при смене режима.")),
                new(_rows.Length == 0 ? ServerRow : AiActions, UiText.Get("Проверьте связь"),
                    UiText.Get("После добавления сервера подключите VPN и нажмите «Проверить». Если используете Firefox, включите в нём системные настройки прокси."),
                    UiText.Get("Можно проверить скорость и сменить сервер, пока VPN подключён.")),
                new(AiServerTools, UiText.Get("Откройте подписки"),
                    UiText.Get("Чтобы управлять подписками, отключите VPN и нажмите «Подписки». Кнопка появится после импорта подписки.")),
                new(haveFeeds ? FeedPicker : AiServerTools, UiText.Get("Выберите подписку"),
                    UiText.Get("Выберите подписку слева и нажмите «Обновить». Чтобы убрать все её серверы, нажмите «Удалить подписку»."),
                    UiText.Get("Удаление из приложения не отменяет оплату."), haveFeeds ? AiList : AiHome)
            ]),
            new(UiText.Get("Домены"), "\uE774", UiText.Get("Добавить сайт"), RightTab.Domains,
            [
                new(DomainEntryBar, UiText.Get("Сайт не открывается?"),
                    UiText.Get("Например, введите rutracker.org и нажмите «В обход». Можно вставить ссылку целиком."),
                    UiText.Get("«Исключить» добавит сайт в исключения.")),
                new(DomainLists, UiText.Get("Проверьте списки"),
                    UiText.Get("В «Обходить» добавляйте сайты, которым нужна стратегия. В «Исключения» — те, что работают без неё."),
                    UiText.Get("Пишите по одному адресу на строку.")),
                new(DomainsToolbar, UiText.Get("Сохраните правки"),
                    UiText.Get("Если правили список вручную, нажмите «Сохранить». Затем обновите страницу сайта."),
                    UiText.Get("Чтобы убрать сайт, удалите его строку и сохраните список."))
            ]),
            new("Telegram", "TelegramIcon", UiText.Get("Включить или отключить мост"), RightTab.Home,
            [
                new(ConnectTelegramButton, UiText.Get("Подключите Telegram"),
                    UiText.Get("Нажмите «Telegram» слева. Подтвердите подключение к прокси в Telegram на компьютере."),
                    UiText.Get("Мост работает и без стратегии.")),
                new(ConnectTelegramButton, UiText.Get("Как отключить мост"),
                    UiText.Get("Нажмите правой кнопкой мыши на «Telegram» и выберите «Отключить мост Telegram»."),
                    UiText.Get("В самом Telegram тоже выключите прокси."))
            ]),
            new(UiText.Get("Журнал"), "\uE9D9", UiText.Get("Найти сообщение об ошибке"), RightTab.Log,
            [
                new(LogBox, UiText.Get("Посмотрите последние строки"),
                    UiText.Get("Повторите действие, которое не получилось. Откройте «Журнал» и найдите запись по времени.")),
                new(LogToolbar, UiText.Get("Как сообщить об ошибке"),
                    UiText.Get("Нажмите «Копировать». Вставьте журнал в Блокнот и оставьте только строки с ошибкой."),
                    UiText.Get("Перед отправкой удалите ключи, ссылки на подписки и личные данные."))
            ]),
            new(UiText.Get("Настройки"), "\uE713", UiText.Get("Запуск с Windows и внешний вид"), RightTab.Settings,
            [
                new(LoginRow, UiText.Get("Запускать автоматически"),
                    UiText.Get("В разделе «Общие» включите «Автозапуск с Windows». При запуске Windows выбранная стратегия включится в фоне.")),
                new(AutoAiRow, UiText.Get("Запуск VPN"),
                    UiText.Get("Включите автоподключение, чтобы при запуске ZapretUI использовать выбранный сервер и нейросети.")),
                new(AutoFeedRow, UiText.Get("Обновление подписок"),
                    UiText.Get("Выберите, как часто обновлять список серверов. Пропущенное обновление запустится при следующем открытии ZapretUI."),
                    UiText.Get("Активное подключение не прервётся.")),
                new(TrayRow, UiText.Get("Свернуть в трей"),
                    UiText.Get("Включите «Сворачивать в трей» и нажмите «−». Открыть окно снова можно через значок рядом с часами."),
                    UiText.Get("Кнопка «×» закрывает приложение.")),
                new(LookPage, UiText.Get("Настройте вид окна"),
                    UiText.Get("В разделе «Оформление» выберите цветовую тему и включите или отключите анимации.")),
                new(SystemPage, UiText.Get("Если запуск не удался"),
                    UiText.Get("В разделе «Система» нажмите «Проверить». Приложение покажет, все ли нужные файлы на месте."))
            ]),
            new(UiText.Get("Игры"), "\uE7FC", UiText.Get("Настроить GameFilter"), RightTab.Settings,
            [
                new(GameFilterRow, UiText.Get("Связь в игре"),
                    UiText.Get("Откройте «Настройки → Система» и включите GameFilter, если не удаётся подключиться к игре или голосовому чату."),
                    UiText.Get("При переключении стратегия перезапустится."))
            ]),
            new(UiText.Get("Статистика"), "\uE9D2", UiText.Get("Скорость сети и ответ сайтов"), RightTab.Statistics,
            [
                new(SpeedCard, UiText.Get("Скорость сети"),
                    UiText.Get("Выберите адаптер и период. Наведите мышь на график, чтобы увидеть скорость приёма и отдачи."),
                    UiText.Get("Учитывается весь трафик адаптера, включая другие приложения.")),
                new(ProbeCard, UiText.Get("Как быстро ответили сайты"),
                    UiText.Get("Здесь показана последняя проверка выбранной стратегии. Чем короче полоса, тем быстрее ответил сайт."),
                    UiText.Get("Для нового замера запустите проверку стратегий."))
            ])
        ];
    }

    private void GuideButton_Click(object sender, RoutedEventArgs e) => ToggleGuide();

    private void ToggleGuide()
    {
        if (GuideLayer.Visibility == Visibility.Visible) { CloseGuide(); return; }
        if (Intro.Visibility == Visibility.Visible) return;
        if (_subscriptionTask != null)
        {
            AiMessage(UiText.Get("Дождитесь завершения импорта, затем откройте инструкцию."), true);
            return;
        }
        PageOffset.BeginAnimation(TranslateTransform.YProperty, null);
        WorkArea.BeginAnimation(OpacityProperty, null);
        _savedFocus = Keyboard.FocusedElement;
        _savedAiPage = VpnAppsPage.Visibility == Visibility.Visible ? VpnAppsPage : VpnSitesPage.Visibility == Visibility.Visible ? VpnSitesPage : AiImport.Visibility == Visibility.Visible ? AiImport :
            AiList.Visibility == Visibility.Visible ? AiList : AiHome;
        EnsureServersLoaded();
        _chapters = BuildChapters();
        GuideTopics.ItemsSource = _chapters;
        _guideHadDnsPicker = DnsOpen;
        if (_guideHadDnsPicker)
        {
            DnsPicker.Visibility = Visibility.Collapsed;
            StrategyContent.Visibility = Visibility.Visible;
        }
        GuideLayer.Visibility = Visibility.Visible;
        GuideLayer.LayoutUpdated += UpdateSpotlight;
        ShowGuideMenu();
    }

    private void GuideIndex_Click(object sender, RoutedEventArgs e) => ShowGuideMenu();
    private void GuideStart_Click(object sender, RoutedEventArgs e) => StartChapter(0, fullTour: true);
    private void GuidePrev_Click(object sender, RoutedEventArgs e) => MoveGuide(-1);
    private void GuideNext_Click(object sender, RoutedEventArgs e) => MoveGuide(1);
    private void CloseGuide_Click(object sender, RoutedEventArgs e) => CloseGuide();

    private void GuideTopic_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Chapter topic })
            StartChapter(Array.IndexOf(_chapters, topic));
    }

    private void ShowGuideMenu()
    {
        _focusTarget = null;
        GuideCard.Visibility = Visibility.Collapsed;
        GuideMenu.Visibility = Visibility.Visible;
        GuideStart.Focus();
    }

    private void StartChapter(int index, bool fullTour = false)
    {
        _fullTour = fullTour;
        _chapter = index;
        _step = 0;
        ShowStep();
    }

    private void MoveGuide(int delta)
    {
        if (_focusTarget == null) { if (delta > 0) StartChapter(0, fullTour: true); return; }
        _step += delta;
        if (_step < 0)
        {
            if (!_fullTour || _chapter == 0) { ShowGuideMenu(); return; }
            _step = _chapters[--_chapter].Steps.Length - 1;
        }
        if (_step >= _chapters[_chapter].Steps.Length)
        {
            if (!_fullTour || _chapter + 1 == _chapters.Length) { CloseGuide(); return; }
            StartChapter(_chapter + 1, fullTour: true);
            return;
        }
        ShowStep();
    }

    // Only change visibility. Do not call page handlers, read clipboard, ping servers,
    // reload the user's edits, acknowledge the first-run notice or clear the password box.
    private void PreviewAiPage(FrameworkElement? page)
    {
        VpnAppsPage.Visibility = page == VpnAppsPage ? Visibility.Visible : Visibility.Collapsed;
        VpnSitesPage.Visibility = page == VpnSitesPage ? Visibility.Visible : Visibility.Collapsed;
        AiHome.Visibility = page == AiHome ? Visibility.Visible : Visibility.Collapsed;
        AiImport.Visibility = page == AiImport ? Visibility.Visible : Visibility.Collapsed;
        AiList.Visibility = page == AiList ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowStep()
    {
        var chapter = _chapters[_chapter];
        var lesson = chapter.Steps[_step];
        if (chapter.Tab == RightTab.Settings)
        {
            _savedSection ??= HealthChoice.IsChecked == true ? HealthChoice :
                AboutChoice.IsChecked == true ? AboutChoice : UpdatesChoice.IsChecked == true ? UpdatesChoice :
                LookChoice.IsChecked == true ? LookChoice :
                SystemChoice.IsChecked == true ? SystemChoice : GeneralChoice;
            var section = lesson.Target == LookPage ? LookChoice :
                lesson.Target == SystemPage || lesson.Target == GameFilterRow ? SystemChoice : GeneralChoice;
            section.IsChecked = true;
            ShowSection();
        }
        PresentTab(lesson.Target == StrategyList ? RightTab.Strategies : chapter.Tab, preview: true);
        if (chapter.Tab == RightTab.Ai) PreviewAiPage(lesson.AiPage ?? AiHome);
        _focusTarget = lesson.Target;
        GuideMenu.Visibility = Visibility.Collapsed;
        GuideCard.Visibility = Visibility.Visible;
        GuideSection.Text = chapter.Name;
        GuideCount.Text = $"{_step + 1} / {chapter.Steps.Length}";
        GuideTitle.Text = lesson.Title;
        GuideBody.Text = lesson.Body;
        GuideTip.Text = lesson.Tip;
        GuideNote.Visibility = lesson.Tip.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        GuideProgress.Children.Clear();
        for (int i = 0; i < chapter.Steps.Length; i++)
            GuideProgress.Children.Add(new Border {
                Margin = new Thickness(0,0,4,0), CornerRadius = new CornerRadius(2),
                Background = i <= _step ? Accent : BorderSubtle
            });
        bool end = _step == chapter.Steps.Length - 1;
        GuideNext.Content = end && (!_fullTour || _chapter == _chapters.Length - 1) ? UiText.Get("Готово") :
            end ? UiText.Get("Дальше  →") : UiText.Get("Далее  →");
        GuidePrev.Visibility = _step == 0 && (!_fullTour || _chapter == 0) ? Visibility.Collapsed : Visibility.Visible;
        GuideNext.Margin = new Thickness(GuidePrev.Visibility == Visibility.Visible ? 8 : 0, 0, 0, 0);
        GuideScroll.ScrollToTop();
        GuideNext.Focus();
    }

    private void UpdateSpotlight(object? sender, EventArgs e)
    {
        Size area = GuideLayer.RenderSize;
        if (area.Width < 1 || area.Height < 1) return;
        var bounds = new Rect(area);
        Rect spot = Rect.Empty;
        if (_focusTarget is { ActualWidth: > 0, ActualHeight: > 0 } target)
        {
            spot = target.TransformToVisual(GuideLayer).TransformBounds(new Rect(target.RenderSize));
            spot.Inflate(4,4);
            spot.Intersect(bounds);
        }
        if (_lastSpot == spot && _lastLayer == area) return;
        _lastSpot = spot;
        _lastLayer = area;
        var backdrop = new RectangleGeometry(bounds);
        if (spot.IsEmpty)
        {
            GuideOutline.Data = null;
            GuideShade.Data = backdrop;
            return;
        }
        var cutout = new RectangleGeometry(spot, 9, 9);
        GuideShade.Data = new CombinedGeometry(GeometryCombineMode.Exclude, backdrop, cutout);
        GuideOutline.Data = cutout;
        // Use the free space beside the highlighted control.
        bool right = spot.Left < 210;
        double room = right ? area.Width - spot.Right : spot.Left;
        GuideCard.Width = Math.Min(352, Math.Max(192, room - 24));
        GuideCard.Margin = new Thickness(right ? spot.Right + 12 : Math.Max(10, spot.Left - GuideCard.Width - 12), 10, 0, 30);
    }

    private void CloseGuide()
    {
        GuideLayer.LayoutUpdated -= UpdateSpotlight;
        GuideLayer.Visibility = Visibility.Collapsed;
        _focusTarget = null;
        PreviewAiPage(_savedAiPage);
        if (_savedSection != null)
        {
            _savedSection.IsChecked = true;
            _savedSection = null;
            ShowSection();
        }
        if (_guideHadDnsPicker && !_isBenchmarking)
        {
            DnsPicker.Visibility = Visibility.Visible;
            StrategyContent.Visibility = Visibility.Collapsed;
            RenderDns();
        }
        _guideHadDnsPicker = false;
        PresentTab(_currentTab);
        if (_savedFocus is UIElement { IsVisible:true, IsEnabled:true } element) element.Focus();
        else GuideButton.Focus();
        _savedFocus = null;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.F1) { e.Handled = true; ToggleGuide(); return; }
        if (GuideLayer.Visibility != Visibility.Visible) return;
        switch (e.Key)
        {
            case Key.Escape: CloseGuide(); break;
            case Key.Left: MoveGuide(-1); break;
            case Key.Right: MoveGuide(1); break;
            default: return;
        }
        e.Handled = true;
    }
}
