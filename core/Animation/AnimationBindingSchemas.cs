/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

namespace LunarRay.Core.Animation;

[LuaTableSchema("AnimationTweenOptions", "Tween duration and easing.")]
[LuaTableField("duration", "number", Optional = true, Description = "Finite non-negative duration in seconds.")]
[LuaTableField("easing", "string", Optional = true, Description = "Defaults to linear for tween(), or the current easing for individual steps.")]
internal static class AnimationTweenOptionsSchema { }

[LuaTableSchema("AnimationPropertyOptions", "Tween options for property().")]
[LuaTableField("duration", "number", Optional = true, Description = "Finite non-negative duration in seconds.")]
[LuaTableField("easing", "string", Optional = true)]
[LuaTableField("relative", "boolean", Optional = true, Description = "For property(), interpret the value as a delta.")]
internal static class AnimationPropertyOptionsSchema { }

[LuaTableSchema("AnimationPlayOptions", "Direct skeletal playback options.")]
[LuaTableField("loop", "boolean", Optional = true)]
[LuaTableField("speed", "number", Optional = true)]
[LuaTableField("blend", "number", Optional = true, Description = "Blend duration in seconds.")]
internal static class AnimationPlayOptionsSchema { }

[LuaTableSchema("AnimationClipOptions", "Timeline clip playback options.")]
[LuaTableField("loop", "boolean", Optional = true)]
[LuaTableField("speed", "number", Optional = true)]
[LuaTableField("blend", "number", Optional = true, Description = "Blend duration in seconds.")]
[LuaTableField("wait", "boolean", Optional = true, Description = "In a timeline, wait for the clip to finish.")]
internal static class AnimationClipOptionsSchema { }

[LuaTableSchema("AnimationRunOptions", "Timeline playback options.")]
[LuaTableField("replace", "boolean", Optional = true, Description = "Cancel existing timelines for the same target.")]
internal static class AnimationRunOptionsSchema { }

[LuaTableSchema("AnimationVector3", "Complete vector for property().")]
[LuaTableField("x", "number")]
[LuaTableField("y", "number")]
[LuaTableField("z", "number")]
internal static class AnimationVector3Schema { }

[LuaTableSchema("AnimationPropertyColor", "Named RGB channels for property(). Alpha defaults to 255 or the fourth array entry.")]
[LuaTableField("r", "number")]
[LuaTableField("g", "number")]
[LuaTableField("b", "number")]
[LuaTableField("a", "number", Optional = true)]
internal static class AnimationPropertyColorSchema { }

[LuaTableSchema("EquipmentVector3", "Named components override indices 1 to 3. Missing components default to zero for offset and rotation, one for scale.")]
[LuaTableField("x", "number", Optional = true)]
[LuaTableField("y", "number", Optional = true)]
[LuaTableField("z", "number", Optional = true)]
internal static class EquipmentVector3Schema { }

[LuaTableSchema("AnimationColor", "Named RGBA channels override indices 1 to 4. Missing channels default to 255.")]
[LuaTableField("r", "number", Optional = true)]
[LuaTableField("g", "number", Optional = true)]
[LuaTableField("b", "number", Optional = true)]
[LuaTableField("a", "number", Optional = true)]
internal static class AnimationColorSchema { }

[LuaTableSchema("EquipmentWearOptions", "Options for a skinned clothing part.")]
[LuaTableField("tint", "AnimationColor|number[]", Optional = true)]
[LuaTableField("visible", "boolean", Optional = true)]
internal static class EquipmentWearOptionsSchema { }

[LuaTableSchema("EquipmentSocketOptions", "Options for an item attached to a skeletal bone.")]
[LuaTableField("offset", "EquipmentVector3|number[]", Optional = true)]
[LuaTableField("rotation", "EquipmentVector3|number[]", Optional = true)]
[LuaTableField("scale", "number|EquipmentVector3|number[]", Optional = true)]
[LuaTableField("tint", "AnimationColor|number[]", Optional = true)]
[LuaTableField("visible", "boolean", Optional = true)]
internal static class EquipmentSocketOptionsSchema { }
