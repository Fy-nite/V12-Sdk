' {name} - V12 component
Imports V12.Components
Imports V12.Basic.Building

' RootNamespace is {name-to-lower}, so this lands in {name-to-lower}.Components.
Namespace Components

    ''' <summary>Spins the owning element around its Y axis.</summary>
    Public NotInheritable Class {component-name}
        Inherits ScriptableComponent

        ''' <summary>Degrees per second applied to the owning element's Y rotation.</summary>
        Public Property Speed As Single = 45.0F

        Public Overrides Sub Update(deltaTime As Single)
            If Owner Is Nothing Then Return

            Dim transform = Owner.GetOrAddTransform()
            transform.RotationY += Speed * deltaTime
        End Sub
    End Class

End Namespace
