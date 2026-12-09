// {name} - V12 component
package {name-to-lower}.Components

import V12.Components
import V12.Basic.Building

/// Spins the owning element around its Y axis.
class {component-name} : ScriptableComponent {
    /// Degrees per second applied to the owning element's Y rotation.
    prop Speed float32 { get; set }

    init() {
        Speed = 45.0f
    }

    override func Update(deltaTime float32) {
        if let owner = Owner {
            let transform = owner.GetOrAddTransform()
            transform.RotationY = transform.RotationY + Speed * deltaTime
        }
    }
}
