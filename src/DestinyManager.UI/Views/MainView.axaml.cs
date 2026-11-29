using System;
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
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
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
