// SPDX-FileCopyrightText: 2026 C_Quarian
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Content.Shared.Humanoid.Markings;

public sealed partial class MarkingPrototype
{
    [DataField]
    public MarkingSizedStates? SizedStates { get; private set; }

    public int? SanitizeSize(int? size)
    {
        if (SizedStates is not { } sized || size is not { } value)
            return null;

        return Math.Clamp(value, 0, sized.Steps.Count - 1);
    }
}

[DataDefinition]
public sealed partial class MarkingSizedStates
{
    [DataField(required: true)]
    public List<string> Steps = new();

    [DataField]
    public int Default;

    [DataField(required: true)]
    public List<string> States = new();

    public int StepIndex(int? size)
    {
        return Math.Clamp(size ?? Default, 0, Steps.Count - 1);
    }

    public string? State(int sprite, int? size, string tone)
    {
        if (sprite >= States.Count || Steps.Count == 0)
            return null;

        return States[sprite]
            .Replace("{size}", Steps[StepIndex(size)])
            .Replace("{tone}", tone);
    }
}
