using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
        AddHandler(TappedEvent, OnTileTapped, RoutingStrategies.Bubble);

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
            // And Gear › Vendors (live from Bungie, per character).
            if (MainTabs.SelectedItem is TabItem { Content: TabControl { SelectedItem: TabItem { Tag: "vendors" } } } && Vm is { } vvm)
                _ = vvm.EnsureVendorsLoadedAsync();
        };
    }

    /// <summary>Short section names for the phones' bottom bar (Your plan adds its step count).</summary>
    static readonly System.Collections.Generic.Dictionary<string, string> SectionNames = new()
    {
        ["start"] = "Start",
        ["guide"] = "Guide",
        ["gear"] = "Gear",
        ["builds"] = "Builds",
        ["yourplan"] = "Plan",
    };

    /// <summary>Phones: the status line shows one line; tapping it shows the rest (and tapping again folds it).</summary>
    void OnStatusTapped(object? sender, TappedEventArgs e) => StatusText.Classes.Set("expanded", !StatusText.Classes.Contains("expanded"));

    /// <summary>Fashion picker: double-click (or double-tap) a shader or ornament to use it on that piece.</summary>
    void OnPickerDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.PickerSelected is not null) vm.UsePickedCommand.Execute("piece");
    }

    /// <summary>Phones: ••• › Import build...: the same link box as on desktop, opened under the phone menu.</summary>
    void OnPhoneImportClicked(object? sender, RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ImportMenuButton.Flyout?.ShowAt(PhoneMenuButton));

    /// <summary>Phones: ••• › Save as in-game loadout...: the same box as on desktop, opened under the phone menu.</summary>
    void OnPhoneSaveInGameClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(MoreButton)?.ShowAt(PhoneMenuButton));
        _ = vm.OpenSaveInGameAsync();
    }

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
    /// Phones: in place of the section and page tab rows, a bar of the five sections at the bottom (in the
    /// sections' current order) and a row of chips at the top for the selected section's pages.
    /// </summary>
    void RefreshSections()
    {
        if (!Root.Classes.Contains("narrow")) return;
        if (_syncingSections) return;
        _syncingSections = true;
        try
        {
            SectionBar.Children.Clear();
            foreach (var section in MainTabs.Items.OfType<TabItem>())
            {
                var tag = section.Tag as string ?? "";
                var name = SectionNames.TryGetValue(tag, out var known) ? known : section.Header?.ToString() ?? "";
                // "YOUR PLAN (17)" → "Plan (17)"
                if (section.Header?.ToString() is { } header && header.IndexOf('(') is >= 0 and var open) name += " " + header[open..];
                var button = new Button { Content = name.ToUpperInvariant(), Tag = section };
                button.Classes.Add("sectionTab");
                button.Classes.Set("selected", ReferenceEquals(section, MainTabs.SelectedItem));
                button.Click += (_, _) => MainTabs.SelectedItem = section;
                SectionBar.Children.Add(button);
            }

            PageChips.Children.Clear();
            Button? selectedChip = null;
            if (MainTabs.SelectedItem is TabItem { Content: TabControl sub })
            {
                foreach (var page in sub.Items.OfType<TabItem>())
                {
                    var chip = new Button { Content = page.Header?.ToString() ?? "" };
                    chip.Classes.Add("chip");
                    var selected = ReferenceEquals(page, sub.SelectedItem);
                    chip.Classes.Set("selected", selected);
                    if (selected) selectedChip = chip;
                    chip.Click += (_, _) => sub.SelectedItem = page;
                    PageChips.Children.Add(chip);
                }
            }
            // Keep the selected page's chip in view when the row is wider than the screen.
            if (selectedChip is not null)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => selectedChip.BringIntoView(), Avalonia.Threading.DispatcherPriority.Background);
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
        // Phones use the tap menu instead (a quick double tap there shouldn't move gear by itself).
        if (IsPhoneTap(e)) return;
        if (TileFrom(e.Source) is { } tile && Vm is { } vm)
            _ = vm.EquipAsync(tile.Item);
    }

    bool IsPhoneTap(TappedEventArgs e) => Root.Classes.Contains("narrow") || e.Pointer?.Type == PointerType.Touch;

    /// <summary>
    /// Phones (and touch screens): tapping an item opens its menu: details (what the desktop tooltip shows),
    /// then Equip / Move / Vault / Lock, since dragging by finger is awkward and phones have no hover.
    /// </summary>
    void OnTileTapped(object? sender, TappedEventArgs e)
    {
        if (!IsPhoneTap(e) || Vm is not { } vm) return;
        for (var v = e.Source as Visual; v is not null; v = v.GetVisualParent())
        {
            if (v is not Border { DataContext: ItemTile tile } border || !border.Classes.Contains("tile")) continue;
            e.Handled = true;
            var width = Math.Max(240, Math.Min(320, Bounds.Width - 56));
            var panel = new StackPanel { Spacing = 6, Width = width };
            var flyout = new Flyout { Content = panel, Placement = PlacementMode.Bottom };
            panel.Children.Add(new TextBlock { Text = tile.Item.Name, FontWeight = Avalonia.Media.FontWeight.SemiBold, FontSize = 16, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            var details = new TextBlock { Text = MainViewModel.ItemDetails(tile), FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            details.Classes.Add("dim");
            panel.Children.Add(details);
            foreach (var choice in vm.ItemChoices(tile.Item))
            {
                var button = new Button { Content = choice.Label, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, MinHeight = 44, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
                if (choice.Primary) button.Classes.Add("accent");
                button.Click += (_, _) =>
                {
                    flyout.Hide();
                    _ = choice.Run();
                };
                panel.Children.Add(button);
            }
            flyout.ShowAt(border);
            return;
        }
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
