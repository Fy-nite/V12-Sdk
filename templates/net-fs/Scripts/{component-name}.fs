// {name} - V12 component
namespace {name-to-lower}.Components

open V12.Components
open V12.Basic.Building

/// Spins the owning element around its Y axis.
[<Sealed>]
type {component-name}() =
    inherit ScriptableComponent()

    /// Degrees per second applied to the owning element's Y rotation.
    member val Speed = 45.0f with get, set

    override this.Update(deltaTime: float32) =
        match this.Owner with
        | null -> ()
        | owner ->
            let mutable transform = owner.GetOrAddTransform()
            transform.RotationY <- transform.RotationY + this.Speed * deltaTime
