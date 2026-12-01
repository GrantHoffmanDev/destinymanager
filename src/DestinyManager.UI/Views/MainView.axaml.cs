using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DestinyManager.App.ViewModels;

namespace DestinyManager.App.Views;

public partial class MainView : UserControl
{
    const double DragThreshold = 8;

    ItemTile? _dragTile;
    Point _pressPoint;
    bool _dragging;
    Border? _hoverTarget;

    public MainView()
    {
        InitializeComponent();

        // Inventory-tab drag and drop, handled at window level so it works across every column.
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Tunnel);
        AddHandler(DoubleTappedEvent, OnDoubleTapped, RoutingStrategies.Bubble);

        InitTabReordering();

        // Phone-sized screens get the "narrow" layout (styles in MainView.axaml).
        SizeChanged += (_, _) => UpdateNarrow();
        DataContextChanged += (_, _) =>
        {
            UpdateNarrow();
            if (Vm is { } vm)
                vm.PropertyChanged += (_, e) =>
                {
                    // Tab headers carry counts ("Plan (18)"): keep the Section dropdown's names current.
                    if (e.PropertyName?.EndsWith("Header", StringComparison.Ordinal) == true) RefreshSections();
                };
        };

        MainTabs.SelectionChanged += (_, e) =>
        {
            // A section or one of its pages changed (not a dropdown inside a page).
            if (e.Source is TabControl tc && (ReferenceEquals(tc, MainTabs) || tc.Classes.Contains("subTabs"))) RefreshSections();
            // The Guide downloads its quest data the first time it's opened.
            if (MainTabs.SelectedItem is TabItem { Tag: "guide" } && Vm is { } vm) _ = vm.Guide.EnsureLoadedAsync();
            // So does Gear › Fashion (shaders and ornaments).
            if (MainTabs.SelectedItem is TabItem { Content: TabControl { SelectedItem: TabItem { Tag: "fashion" } } } && Vm is { } fvm)
                _ = fvm.EnsureFashionLoadedAsync();
        };
        SectionPicker.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            if (_syncingSections || SectionPicker.SelectedIndex < 0 || SectionPicker.SelectedIndex >= _pages.Count) return;
            var (section, sub, page) = _pages[SectionPicker.SelectedIndex];
            MainTabs.SelectedItem = section;
            if (sub is not null) sub.SelectedItem = page;
        };
    }

    /// <summary>Section names for the phone dropdown ("Gear › Inventory").</summary>
    static readonly System.Collections.Generic.Dictionary<string, string> SectionNames = new()
    {
        ["start"] = "Start here",
        ["guide"] = "Guide",
        ["gear"] = "Gear",
        ["builds"] = "Builds",
        ["yourplan"] = "Your plan",
    };

    /// <summary>Every page the phone dropdown lists: its section, the section's page tabs (if any) and the page.</summary>
    System.Collections.Generic.List<(TabItem section, TabControl? sub, TabItem page)> _pages = [];

    /// <summary>
    /// Import build ▼ → Import: start the import, then close the link box. (Done here rather than with a
    /// Command binding: closing the box detaches the button from the page, which dropped the command before it ran.)
    /// </summary>
    void OnImportClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.ImportBuildCommand.CanExecute(null)) vm.ImportBuildCommand.Execute(null);
        ImportMenuButton.Flyout?.Hide();
    }

    /// <summary>••• → Save as in-game loadout...: open the save box (after the menu closes) and read the character's slots.</summary>
    void OnSaveInGameClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Avalonia.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(MoreButton));
        _ = vm.OpenSaveInGameAsync();
    }

    public const double NarrowWidth = 760;
    bool _syncingSections;

    void UpdateNarrow()
    {
        var narrow = Bounds.Width > 0 && Bounds.Width < NarrowWidth;
        if (Root.Classes.Contains("narrow") != narrow)
        {
            Root.Classes.Set("narrow", narrow);
            RefreshSections();
        }
        if (Vm is { } vm && vm.IsNarrow != narrow) vm.IsNarrow = narrow;

        // Pop-up boxes (Import build, Save in game) live outside the page, so phone styles don't reach them:
        // keep them inside the screen, leaving room for the pop-up's own padding.
        var boxWidth = Bounds.Width > 0 ? Math.Min(380, Bounds.Width - 56) : 380;
        ImportBox.Width = SaveInGameBox.Width = Math.Max(240, boxWidth);
    }

    /// <summary>
    /// Phones: one dropdown lists every page ("Gear › Inventory", in the sections' current order) and follows
    /// the selected one, in place of the section and page tab rows.
    /// </summary>
    void RefreshSections()
    {
        if (!Root.Classes.Contains("narrow")) return;
        _syncingSections = true;
        try
        {
            _pages = [];
            var labels = new System.Collections.Generic.List<string>();
            foreach (var section in MainTabs.Items.OfType<TabItem>())
            {
                var name = SectionNames.TryGetValue(section.Tag as string ?? "", out var known) ? known : section.Header?.ToString() ?? "";
                if (section.Content is TabControl sub)
                {
                    foreach (var page in sub.Items.OfType<TabItem>())
                    {
                        _pages.Add((section, sub, page));
                        labels.Add($"{name}  ›  {page.Header}");
                    }
                }
                else
                {
                    _pages.Add((section, null, section));
                    labels.Add(name);
                }
            }
            SectionPicker.ItemsSource = labels;
            SectionPicker.SelectedIndex = _pages.FindIndex(p => ReferenceEquals(p.section, MainTabs.SelectedItem)
                && (p.sub is null || ReferenceEquals(p.page, p.sub.SelectedItem)));
        }
        finally
        {
            _syncingSections = false;
        }
    }

    MainViewModel? Vm => DataContext as MainViewModel;

    static ItemTile? TileFrom(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Border b && b.Classes.Contains("tile") && b.DataContext is ItemTile t) return t;
        return null;
    }

    (BucketCell? cell, bool equip, Border? border) DropTargetAt(Point windowPoint)
    {
        for (var v = this.InputHitTest(windowPoint) as Visual; v is not null; v = v.GetVisualParent())
        {
            if (v is not Border b || b.DataContext is not BucketCell cell) continue;
            if (b.Classes.Contains("equipSlot")) return (cell, true, b);
            if (b.Classes.Contains("cell")) return (cell, false, b);
        }
        return (null, false, null);
    }

    void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Touch drags scroll the page; moving gear by finger would be too easy to do by accident.
        // On touch screens, double-tap an item to equip it instead.
        if (e.Pointer.Type == PointerType.Touch || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragTile = null;
            return;
        }
        _dragTile = TileFrom(e.Source);
        _dragging = false;
        _pressPoint = e.GetPosition(this);
    }

    void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTile is null) return;
        var p = e.GetPosition(this);

        if (!_dragging)
        {
            if (Math.Abs(p.X - _pressPoint.X) + Math.Abs(p.Y - _pressPoint.Y) < DragThreshold) return;
            _dragging = true;
            RemoteImage.SetUrl(DragGhostImage, _dragTile.IconUrl);
            DragGhost.IsVisible = true;
        }

        var local = e.GetPosition(DragLayer);
        Canvas.SetLeft(DragGhost, local.X - 24);
        Canvas.SetTop(DragGhost, local.Y - 24);

        var (_, _, border) = DropTargetAt(p);
        if (!ReferenceEquals(border, _hoverTarget))
        {
            _hoverTarget?.Classes.Remove("droptarget");
            _hoverTarget = border;
            _hoverTarget?.Classes.Add("droptarget");
        }
    }

    void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragTile is null) return;
        var tile = _dragTile;
        var wasDragging = _dragging;
        var (cell, equip, _) = DropTargetAt(e.GetPosition(this));
        EndDrag();

        if (!wasDragging) return;
        e.Handled = true;
        if (cell is not null && Vm is { } vm)
            _ = vm.MoveItemAsync(tile.Item, cell.CharacterId, equip && cell.IsCharacter);
    }

    void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (TileFrom(e.Source) is { } tile && Vm is { } vm)
            _ = vm.EquipAsync(tile.Item);
    }

    void EndDrag()
    {
        _dragTile = null;
        _dragging = false;
        DragGhost.IsVisible = false;
        _hoverTarget?.Classes.Remove("droptarget");
        _hoverTarget = null;
    }
}
