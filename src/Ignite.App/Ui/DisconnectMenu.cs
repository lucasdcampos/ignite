using System.Numerics;
using Hexa.NET.ImGui;

namespace Ignite.App.Ui;

/// <summary>
/// The choice offered when ending a stream: just disconnect, or also put the PS5 in rest mode
/// (the ctrl channel's rest mode message, docs/protocol/06-ctrl.md).
/// </summary>
internal static class DisconnectMenu
{
    public const string Id = "disconnect-menu";

    /// <summary>Draws the menu when it is open, at <paramref name="position"/>; returns true to rest, false to only disconnect, null for no choice yet.</summary>
    /// <param name="pivot">Which corner of the menu sits at <paramref name="position"/>.</param>
    public static bool? Draw(Vector2 position, Vector2 pivot)
    {
        ImGui.SetNextWindowPos(position, ImGuiCond.Always, pivot);
        if (!Widgets.BeginMenu(Id, 320))
            return null;
        bool? rest = null;
        if (Widgets.MenuItem(Icons.LogOut, "Disconnect"))
            rest = false;
        if (Widgets.MenuItem(Icons.Power, "Disconnect and put the PS5 in rest mode"))
            rest = true;
        Widgets.EndMenu();
        return rest;
    }
}
