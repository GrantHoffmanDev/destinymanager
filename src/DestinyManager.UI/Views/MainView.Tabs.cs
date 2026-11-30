using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace DestinyManager.App.Views;

/// <summary>
/// Lets the user reorder the main tabs and remembers the order. Dragging "picks up" the tab:
/// a floating copy follows the mouse, the original fades, and a bar shows where it will land.
/// Right-clicking a tab offers the same moves as menu items.
/// </summary>
public partial class MainView
{
    List<string> _defaultTabOrder = [];
    TabItem? _dragTab;
    Point _tabPressPoint;
    bool _tabDragging;
    TabItem? _tabDropTarget;
    bool _tabDropAfter;

    void InitTabReordering()
    {
        _defaultTabOrder = Tabs().Select(TagOf).ToList();
        foreach (var tab in Tabs())
        {
            tab.ContextMenu = BuildTabMenu(tab);
            ToolTip.SetTip(tab, "Drag to move this tab, or right-click for more options");
            ToolTip.SetShowDelay(tab, 1500);
        }

        AddHandler(PointerPressedEvent, OnTabPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnTabPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnTabPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, (_, _) => EndTabDrag(), RoutingStrategies.Tunnel);

        // Apply the saved order once the view model (which holds the settings) is attached.
        DataContextChanged += (_, _) =>
        {
            if (Vm?.TabOrder is { Count: > 0 } saved) ApplyTabOrder(saved);
        };
    }

    IEnumerable<TabItem> Tabs() => MainTabs.Items.OfType<TabItem>();

    static string TagOf(TabItem tab) => tab.Tag as string ?? "";

    static TabItem? TabFrom(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
        {
            if (v is TabItem t) return t;
            if (v is TabControl) return null; // inside a tab's page, not on a tab header
        }
        return null;
    }

    void ApplyTabOrder(IReadOnlyList<string> order)
    {
        var selected = MainTabs.SelectedItem;
        var tabs = Tabs().ToList();
        var ordered = order.Select(tag => tabs.FirstOrDefault(t => TagOf(t) == tag)).OfType<TabItem>()
            .Concat(tabs.Where(t => !order.Contains(TagOf(t)))) // tabs added in newer versions go at the end
            .ToList();

        MainTabs.Items.Clear();
        foreach (var tab in ordered) MainTabs.Items.Add(tab);
        MainTabs.SelectedItem = selected ?? ordered.FirstOrDefault();
    }

    /// <param name="newIndex">Position among the other tabs (the moved tab excluded).</param>
    void MoveTab(TabItem tab, int newIndex)
    {
        var tabs = Tabs().ToList();
        tabs.Remove(tab);
        tabs.Insert(Math.Clamp(newIndex, 0, tabs.Count), tab);
        var order = tabs.Select(TagOf).ToList();
        ApplyTabOrder(order);
        Vm?.SaveTabOrder(order);
    }

    ContextMenu BuildTabMenu(TabItem tab)
    {
        MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }

        int Index() => Tabs().ToList().IndexOf(tab);
        var menu = new ContextMenu();
        menu.Items.Add(Item("Move to start", () => MoveTab(tab, 0)));
        menu.Items.Add(Item("Move left", () => MoveTab(tab, Index() - 1)));
        menu.Items.Add(Item("Move right", () => MoveTab(tab, Index() + 1)));
        menu.Items.Add(Item("Move to end", () => MoveTab(tab, int.MaxValue)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Reset tab order", () =>
        {
            ApplyTabOrder(_defaultTabOrder);
            Vm?.SaveTabOrder(null);
        }));
        return menu;
    }

    // ------------------------------------------------------------ drag

    void OnTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Touch: a tap switches tabs; reordering is for mouse users only.
        if (e.Pointer.Type == PointerType.Touch || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Only sections can be moved; the pages inside a section keep their order.
        _dragTab = TabFrom(e.Source) is { } t && Tabs().Contains(t) ? t : null;
        _tabDragging = false;
        _tabPressPoint = e.GetPosition(this);
    }

    void OnTabPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTab is null) return;
        var p = e.GetPosition(this);

        if (!_tabDragging)
        {
            if (Math.Abs(p.X - _tabPressPoint.X) < DragThreshold) return;
            _tabDragging = true;
            _dragTab.Classes.Add("tabdragging");
            TabGhostText.Text = _dragTab.Header?.ToString() ?? "";
            TabGhost.IsVisible = true;
            Cursor = new Cursor(StandardCursorType.DragMove);
        }

        // The floating tab follows the mouse.
        var local = e.GetPosition(DragLayer);
        Canvas.SetLeft(TabGhost, local.X - 24);
        Canvas.SetTop(TabGhost, local.Y - 16);

        // Show a bar where the tab will land.
        (_tabDropTarget, _tabDropAfter) = DropSlot(p);
        if (_tabDropTarget?.TranslatePoint(new Point(0, 0), DragLayer) is { } origin)
        {
            Canvas.SetLeft(TabDropBar, origin.X + (_tabDropAfter ? _tabDropTarget.Bounds.Width : 0) - 2);
            Canvas.SetTop(TabDropBar, origin.Y + 2);
            TabDropBar.Height = Math.Max(16, _tabDropTarget.Bounds.Height - 4);
            TabDropBar.IsVisible = true;
        }
        else
        {
            TabDropBar.IsVisible = false;
        }
    }

    /// <summary>The tab nearest the mouse along the tab strip, and whether to drop after it.</summary>
    (TabItem? target, bool after) DropSlot(Point windowPoint)
    {
        var tabs = Tabs().ToList();
        foreach (var tab in tabs)
        {
            if (tab.TranslatePoint(new Point(0, 0), this) is not { } o) continue;
            var withinStrip = Math.Abs(windowPoint.Y - (o.Y + tab.Bounds.Height / 2)) < tab.Bounds.Height * 1.5;
            if (!withinStrip) return (null, false); // too far above or below the tab strip
            if (windowPoint.X < o.X + tab.Bounds.Width)
                return (tab, windowPoint.X > o.X + tab.Bounds.Width / 2);
        }
        return tabs.Count > 0 ? (tabs[^1], true) : (null, false); // past the last tab: drop at the end
    }

    void OnTabPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragTab is null) return;
        var dragged = _dragTab;
        var wasDragging = _tabDragging;
        var target = _tabDropTarget;
        var after = _tabDropAfter;
        EndTabDrag();

        if (!wasDragging) return;
        e.Handled = true;
        if (target is null || ReferenceEquals(target, dragged)) return;

        var others = Tabs().Where(t => !ReferenceEquals(t, dragged)).ToList();
        MoveTab(dragged, others.IndexOf(target) + (after ? 1 : 0));
    }

    void EndTabDrag()
    {
        _dragTab?.Classes.Remove("tabdragging");
        TabGhost.IsVisible = false;
        TabDropBar.IsVisible = false;
        if (_tabDragging) Cursor = null;
        _dragTab = null;
        _tabDropTarget = null;
        _tabDragging = false;
    }
}
