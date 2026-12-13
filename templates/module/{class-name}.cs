// {name} - V12 module
using System;
using System.Collections.Generic;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Modules;
using V12.Components.UI;

namespace {identifier};

/// <summary>
/// Example V12 module: adds a clickable screen-space button to the running
/// game. <see cref="Start"/> receives the live <see cref="GameRoot"/> through
/// <see cref="ModuleContext"/>, so everything the host process can do is
/// available here - replace the click handler with your own behaviour.
/// </summary>
public sealed class {class-name} : IV12Module
{
    /// <summary>Stable module id, used for diagnostics and dependencies.</summary>
    public string Name => "{name-to-lower}";

    public string? Version => "1.0.0";
    public IReadOnlyList<string> Dependencies => Array.Empty<string>();

    private GameRoot? _root;
    private IWorldElement? _canvas;
    private int _clicks;

    public bool Start(ModuleContext context)
    {
        _root = context.Root;

        var canvas = new Element("{identifier}Canvas");
        canvas.AddComponent(new CanvasComponent
        {
            ScreenSpace = true,
            Overlay = true,
            AnchorX = 0f,
            AnchorY = 0f,
        });

        var button = new Element("{identifier}Button");
        // V12.Components.UI.ButtonComponent is the screen widget (OnClick).
        // The legacy V12.Components.ButtonComponent is the raycast-interact
        // button (OnPressed) - do not use it for HUD buttons.
        button.AddComponent(new ButtonComponent("Click me", () =>
        {
            _clicks++;
            context.Log.Information("{class-name} clicked {Count} time(s)", _clicks);
        }));
        button.AddComponent(new LayoutElementComponent
        {
            PreferredWidth = 160,
            PreferredHeight = 40,
        });
        canvas.AddChild(button);

        // The persistent world is captured every frame even when no game
        // world is selected, and survives scene switches. SelectedWorld may
        // still be null at Start() time and is swapped by the game.
        _root.PersistentWorld.AddElement(canvas);
        _root.MarkRenderDirty();

        _canvas = canvas;
        return true;
    }

    public void Dispose()
    {
        if (_canvas is not null)
            _root?.PersistentWorld.RemoveElement(_canvas);
        _canvas = null;
        _root = null;
    }
}
