// Ported from DeepLagoon by Nebula.
// Nebula: only the anatomy fit is ported. The parts come from the genital markings of the torso organ instead of the
// DeepLagoon body feature catalog, and the face, hair and species anatomy displacement fits are left out.
using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client._DeepLagoon.Tattoos;
using Content.Client.Inventory;
using Content.Shared._LuaM.Clothing;
using Content.Shared._Nebula.Humanoid.Markings;
using Content.Shared.Armor;
using Content.Shared.Body;
using Content.Shared.Clothing;
using Content.Shared.Clothing.Components;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Inventory;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.Utility;
using Robust.Shared.Containers;
using Robust.Shared.Graphics;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Color = Robust.Shared.Maths.Color;

namespace Content.Client._DeepLagoon.BodyCustomization;

/// <summary>
/// Fits soft clothing to the genitals it covers, so a jumpsuit or coat shows the shape of the breasts under it.
/// Geometry is cached and uploaded only on appearance/equipment changes; the original RSI still supplies animation,
/// direction, lighting and tint. No RSI or texture shared with another character is modified.
/// </summary>
public sealed partial class ClothingBodyFitSystem : EntitySystem
{
    private const string ShaderId = "DeepLagoonClothingBodyFit";
    private const int IdleCacheLimit = 128;

    /// <summary>
    /// Nebula: the largest size step fabric follows. Bigger breasts still stretch clothing only this far,
    /// so a garment keeps a readable shape and stays clear of the hands.
    /// </summary>
    private const int MaxFitStep = 4;

    /// <summary>
    /// Nebula: slots whose clothing can stretch, with the Lua underwear slots in place of DeepLagoon's.
    /// </summary>
    private static readonly string[] FitSlots = ["jumpsuit", "outerClothing", "neck", "underwearb", "underweart"];

    /// <summary>
    /// Underwear only partly covers a part, so it is fitted even where it leaves skin showing.
    /// </summary>
    private static bool IsUnderwear(string slot) => slot is "underwearb" or "underweart";

    [Dependency] private SpriteSystem _sprites = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceCache _resources = default!;
    [Dependency] private MarkingManager _markings = default!;
    [Dependency] private SharedContainerSystem _containers = default!;

    private readonly Dictionary<string, Map> _maps = new();
    private readonly Dictionary<EntityUid, List<Fit>> _fits = new();
    private readonly HashSet<EntityUid> _queued = new();
    private long _lastUse;

    private sealed class Map(OwnedTexture? texture, Vector2 scale)
    {
        public readonly OwnedTexture? Texture = texture;
        public readonly Vector2 Scale = scale;
        public int Users;
        public long LastUse;
    }

    private sealed record Fit(string Slot, object Key, SpriteComponent.Layer Layer, Vector2 Scale,
        ShaderInstance? OriginalShader, ProtoId<ShaderPrototype>? OriginalShaderId,
        SpriteComponent.Layer? Displacement, bool DisplacementVisible, string Helper,
        HashSet<string> Revealed, ShaderInstance Shader, Map Map);

    private sealed record Part(string Kind, List<SpriteComponent.Layer> Layers, List<RSI.State> Shapes,
        List<RSI.State> Anchors);

    public override void Initialize()
    {
        base.Initialize();

        // Nebula: clothing re-renders its layers on equip and on appearance changes, so fit again after each render
        SubscribeLocalEvent<HumanoidProfileComponent, EquipmentVisualsUpdatedEvent>(OnEquipmentVisualsUpdated);
        // Component lifecycle subscriptions belong to their owning systems. Observe removal without
        // competing with SpriteSystem for an exclusive event.
        EntityManager.ComponentRemoved += OnComponentRemoved;
    }

    private void OnEquipmentVisualsUpdated(EntityUid uid, HumanoidProfileComponent component, EquipmentVisualsUpdatedEvent args)
    {
        Queue(uid);
    }

    private void OnComponentRemoved(RemovedComponentEventArgs args)
    {
        if (args.BaseArgs.Component is SpriteComponent or HumanoidProfileComponent)
        {
            _queued.Remove(args.BaseArgs.Owner);
            Clear(args.BaseArgs.Owner);
        }
    }

    /// <summary>
    /// Nebula: fits the body again on the next frame, after the clothing and marking layers of this frame exist.
    /// </summary>
    public void Queue(EntityUid uid)
    {
        _queued.Add(uid);
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        if (_queued.Count == 0)
            return;

        var queued = _queued.ToArray();
        _queued.Clear();
        foreach (var uid in queued)
        {
            if (!Deleted(uid))
                Refresh(uid);
        }
    }

    private void Refresh(EntityUid uid)
    {
        foreach (var slot in FitSlots)
            ClearSlot(uid, slot);

        if (!TryComp<SpriteComponent>(uid, out var sprite) ||
            !TryComp<InventoryComponent>(uid, out var inventory) ||
            !TryComp<InventorySlotsComponent>(uid, out var slots))
            return;

        var parts = GenitalParts(uid, sprite);
        if (parts.Count == 0)
            return;

        var body = BodyLayers(sprite, HumanoidVisualLayers.Chest, HumanoidVisualLayers.LLeg, HumanoidVisualLayers.RLeg);
        if (body.Count == 0)
            return;
        var hands = BodyLayers(sprite, HumanoidVisualLayers.LHand, HumanoidVisualLayers.RHand);

        var items = _inventory.GetSlotEnumerator((uid, inventory));
        while (items.NextItem(out var item, out var slot))
        {
            if (FitSlots.Contains(slot.Name) &&
                IsSoft(item) &&
                slots.VisualLayerKeys.TryGetValue(slot.Name, out var keys))
                ApplyParts(uid, slot.Name, sprite, keys, body, parts, hands);
        }
    }

    /// <summary>
    /// Nebula: the shapes of the genital markings on the body's organs. Each sprite of a marking and of its
    /// child markings (the back half of breasts) is a side; the anchor is its smallest size, where it attaches.
    /// </summary>
    private List<Part> GenitalParts(EntityUid uid, SpriteComponent sprite)
    {
        var parts = new List<Part>();
        if (!_containers.TryGetContainer(uid, BodyComponent.ContainerID, out var organs) ||
            !sprite.LayerMapTryGet(HumanoidVisualLayers.Chest, out var chestIndex) ||
            sprite[chestIndex] is not SpriteComponent.Layer chest)
            return parts;

        foreach (var organ in organs.ContainedEntities)
        {
            if (!TryComp<VisualOrganMarkingsComponent>(organ, out var organMarkings))
                continue;

            var tone = _prototypes.Resolve(organMarkings.MarkingData.Group, out var group) ? group.ArtTone : string.Empty;
            foreach (var (layer, markings) in organMarkings.Markings)
            {
                if (!GenitalLayers.IsGenital(layer))
                    continue;

                foreach (var marking in markings)
                {
                    if (!_markings.TryGetMarking(marking, out var proto) || proto.SizedStates == null)
                        continue;

                    var layers = new List<SpriteComponent.Layer>();
                    var shapes = new List<RSI.State>();
                    var anchors = new List<RSI.State>();
                    var size = Math.Min(proto.SizedStates.StepIndex(marking.Size), MaxFitStep);
                    AddSides(proto, size, tone, chest, layers, shapes, anchors);
                    foreach (var suffix in proto.ChildMarkingsSuffix)
                    {
                        if (_prototypes.Resolve<MarkingPrototype>($"{proto.ID}{suffix}", out var child))
                            AddSides(child, size, tone, chest, layers, shapes, anchors);
                    }

                    if (layers.Count > 0)
                        parts.Add(new Part(proto.BodyPart == HumanoidVisualLayers.Breasts ? "breasts" : "groin", layers, shapes, anchors));
                }
            }
        }

        return parts;
    }

    private void AddSides(MarkingPrototype proto, int? size, string tone, SpriteComponent.Layer chest,
        List<SpriteComponent.Layer> layers, List<RSI.State> shapes, List<RSI.State> anchors)
    {
        if (proto.SizedStates is not { } sized)
            return;

        for (var i = 0; i < proto.Sprites.Count; i++)
        {
            if (proto.Sprites[i] is not SpriteSpecifier.Rsi spec)
                continue;

            var rsi = _resources.GetResource<RSIResource>(SpriteSpecifierSerializer.TextureRoot / spec.RsiPath).RSI;
            if (FindState(rsi, sized, i, size, tone) is not { } shape)
                continue;

            // The smallest size that has this side describes where the part attaches to the body.
            RSI.State? anchor = null;
            for (var step = 0; step < sized.Steps.Count && anchor == null; step++)
                anchor = FindState(rsi, sized, i, step, tone);

            // genital markings draw with the body's transform, so the torso layer places them
            layers.Add(chest);
            shapes.Add(shape);
            anchors.Add(anchor ?? shape);
        }
    }

    /// <summary>
    /// The toned art first, then the neutral art, the same order VisualBodySystem draws them in.
    /// </summary>
    private static RSI.State? FindState(RSI rsi, MarkingSizedStates sized, int sprite, int? size, string tone)
    {
        if (sized.State(sprite, size, tone) is { } toned && rsi.TryGetState(toned, out var state))
            return state;

        if (tone.Length > 0 && sized.State(sprite, size, string.Empty) is { } neutral && rsi.TryGetState(neutral, out state))
            return state;

        return null;
    }

    private void ApplyParts(EntityUid uid, string slot, SpriteComponent sprite, HashSet<string> keys,
        List<SpriteComponent.Layer> body, List<Part> parts, List<SpriteComponent.Layer> hands)
    {
        var equipment = new List<(string Key, SpriteComponent.Layer Layer, SpriteComponent.Layer? Displacement)>();
        foreach (var key in keys.ToArray())
        {
            if (!sprite.LayerMapTryGet(key, out var index) ||
                sprite[index] is not SpriteComponent.Layer { ActualState: { } state } layer ||
                layer.CopyToShaderParameters != null ||
                state.RsiDirections is not (RsiDirectionType.Dir4 or RsiDirectionType.Dir8) ||
                state.Size.X > 64 || state.Size.Y > 64 || state.DelayCount * state.Icons.Length > 64)
                continue;
            var shaderName = layer.ShaderPrototype?.Id;
            if (shaderName is not (null or "StencilDraw" or "DisplacedStencilDraw")) continue;
            SpriteComponent.Layer? displacement = null;
            if (sprite.LayerMapTryGet(key + "-displacement", out var displacementIndex))
                displacement = sprite[displacementIndex] as SpriteComponent.Layer;
            if (displacement != null && (displacement.ActualState == null || displacement.ActualState.DelayCount != 1))
                continue;
            equipment.Add((key, layer, displacement));
        }
        // One garment can contain separate shirt, trousers, belt and insignia layers. They must use
        // the same fabric silhouette, otherwise each computes a different warp and opens seams.
        // Snapshot transforms before FitLayer scales any of the live layers for the padded quad.
        var fabric = equipment.Select(e => new SpriteComponent.Layer(e.Layer, sprite)).ToList();
        foreach (var (key, layer, displacement) in equipment)
        {
            try
            {
                FitLayer(uid, slot, key, sprite, layer, displacement, body, parts, fabric, hands, keys, IsUnderwear(slot));
            }
            catch (Exception exception)
            {
                Log.Warning($"Could not fit clothing {key} on {ToPrettyString(uid)}: {exception.Message}");
                ClearSlot(uid, slot);
                break;
            }
        }
        TrimCache();
    }

    private static List<SpriteComponent.Layer> BodyLayers(SpriteComponent sprite, params HumanoidVisualLayers[] parts)
    {
        var result = new List<SpriteComponent.Layer>();
        foreach (var part in parts)
        {
            if (sprite.LayerMapTryGet(part, out var index) &&
                sprite[index] is SpriteComponent.Layer { ActualState: not null } native)
                result.Add(native);
        }
        return result.Distinct().ToList();
    }

    /// <summary>
    /// Fabric stretches, armor and space suits don't. Lab coats and winter coats have minor armor and still count as fabric.
    /// </summary>
    private bool IsSoft(EntityUid item)
    {
        // Nebula: hardsuits and EVA suits carry speed tiered footsteps; DeepLagoon marks their bases rigid by hand
        if (!HasComp<ClothingComponent>(item) || HasComp<SpeedTieredFootstepsComponent>(item))
            return false;

        return !TryComp<ArmorComponent>(item, out var armor) ||
               !armor.Modifiers.Coefficients.Any(p => p.Key.Id is "Blunt" or "Slash" or "Piercing" && p.Value < .8f) &&
               !armor.Modifiers.FlatReductions.Any(p => p.Key.Id is "Blunt" or "Slash" or "Piercing" && p.Value > 0);
    }

    private void FitLayer(EntityUid uid, string slot, string key, SpriteComponent sprite,
        SpriteComponent.Layer layer, SpriteComponent.Layer? displacement, List<SpriteComponent.Layer> body,
        List<Part> parts, List<SpriteComponent.Layer> fabric, List<SpriteComponent.Layer> hands, HashSet<string> keys,
        bool partialCoverage)
    {
        var signature = new StringBuilder().Append(sprite.NoRotation).Append(partialCoverage);
        AppendKey(signature, layer);
        if (displacement != null) AppendKey(signature, displacement);
        signature.Append("|fabric|");
        foreach (var f in fabric) AppendKey(signature, f);
        signature.Append("|body|");
        foreach (var b in body) AppendKey(signature, b);
        signature.Append("|hands|");
        foreach (var h in hands) AppendKey(signature, h);
        foreach (var part in parts)
        {
            signature.Append("|part|").Append(part.Kind);
            for (var i = 0; i < part.Layers.Count; i++)
            {
                AppendKey(signature, part.Layers[i], part.Shapes[i]);
                AppendKey(signature, part.Layers[i], part.Anchors[i]);
            }
        }
        var mapKey = signature.ToString();
        if (!_maps.TryGetValue(mapKey, out var map))
        {
            map = BuildMap(layer, displacement, body, parts, fabric, hands, partialCoverage);
            _maps.Add(mapKey, map);
        }
        map.LastUse = ++_lastUse;
        if (map.Texture == null) return;
        ApplyMap(uid, slot, key, sprite, layer, displacement, keys, map);
    }

    private void ApplyMap(EntityUid uid, string slot, object key, SpriteComponent sprite,
        SpriteComponent.Layer layer, SpriteComponent.Layer? displacement, HashSet<string> keys, Map map)
    {
        if (map.Texture == null) return;
        var shader = _prototypes.Index<ShaderPrototype>(ShaderId).InstanceUnique();
        var helperKey = key + "-body-fit-source";
        var fit = new Fit(slot, key, layer, layer.Scale, layer.Shader, layer.ShaderPrototype,
            displacement, displacement?.Visible ?? false, helperKey, keys, shader, map);
        if (!_fits.TryGetValue(uid, out var fits)) _fits[uid] = fits = new List<Fit>();
        fits.Add(fit);
        map.Users++;
        if (layer.Shader != null) shader.Stencil = layer.Shader.Stencil;
        shader.SetParameter("fitMap", map.Texture);
        var state = layer.ActualState!;
        shader.SetParameter("frameSize", (Vector2) state.Size);
        shader.SetParameter("frameCount", state.DelayCount);
        shader.SetParameter("directionCount", state.Icons.Length);
        // Pack each rectangle into one uniform location to stay below the stock
        // client's signed-byte uniform cache limit, without reducing frame capacity.
        // Color arrays are converted to linear on upload; pre-encode numeric bounds.
        var bounds = new Color[64];
        for (var direction = 0; direction < state.Icons.Length; direction++)
        for (var frame = 0; frame < state.DelayCount; frame++)
        {
            var texture = state.GetFrame((RsiDirection) direction, frame);
            var region = texture is AtlasTexture atlas ? atlas.SubRegion : new UIBox2(0, 0, texture.Width, texture.Height);
            var backing = texture is AtlasTexture a ? a.SourceTexture : texture;
            var i = direction * state.DelayCount + frame;
            bounds[i] = Color.ToSrgb(new Color(
                region.Left / backing.Width, 1 - region.Bottom / backing.Height,
                region.Right / backing.Width, 1 - region.Top / backing.Height));
        }
        shader.SetParameter("directionBounds", bounds);
        // A non-drawing copy supplies the frame's atlas extent and dirties the sampler binding.
        // Its origin can change between queued draws; the shader reads the origin from each quad.
        var helper = new SpriteComponent.Layer(layer, sprite)
        {
            CopyToShaderParameters = new SpriteComponent.CopyToShaderParameters(key) { ParameterUV = "sourceUV" },
        };
        sprite.LayerMapTryGet(key, out var index);
        var helperIndex = _sprites.AddLayer((uid, sprite), helper, index);
        sprite.LayerMapSet(helperKey, helperIndex);
        keys.Add(helperKey);
        if (displacement != null) displacement.Visible = false;
        sprite.LayerMapTryGet(key, out index);
        sprite.LayerSetShader(index, shader, ShaderId);
        sprite.LayerSetScale(index, fit.Scale * map.Scale);
    }

    private static void AppendKey(StringBuilder key, SpriteComponent.Layer layer, RSI.State? shape = null)
    {
        var state = shape ?? layer.ActualState;
        key.Append('|').Append(state?.RSI.Path).Append(':').Append(state?.StateId)
            .Append(':').Append(layer.Scale).Append(':').Append(layer.Offset).Append(':').Append(layer.Rotation)
            .Append(':').Append(layer.DirOffset);
    }

    private static Map BuildMap(SpriteComponent.Layer garment, SpriteComponent.Layer? displacement,
        List<SpriteComponent.Layer> body, List<Part> parts, List<SpriteComponent.Layer> fabric,
        List<SpriteComponent.Layer> hands, bool partialCoverage)
    {
        var state = garment.ActualState!;
        var width = state.Size.X;
        var height = state.Size.Y;
        var padding = Math.Max(width, height) / 2;
        var directions = state.Icons.Length;
        using var atlas = new Image<Rgba32>(width + padding * 2, (height + padding * 2) * directions);
        var frames = new Dictionary<(RSI.State, int, int), Image<Rgba32>>();
        var changed = false;
        try
        {
            for (var direction = 0; direction < directions; direction++)
            {
                var worldDirection = direction;
                for (var d = 0; d < directions; d++)
                    if ((int) ((RsiDirection) d).OffsetRsiDir(garment.DirOffset) == direction) worldDirection = d;
                garment.GetLayerDrawMatrix((RsiDirection) worldDirection, out var garmentMatrix);
                using var skin = new Image<Rgba32>(width, height);
                foreach (var layer in body)
                    Composite(skin, layer, layer.ActualState!, worldDirection, garmentMatrix);
                using var handMask = new Image<Rgba32>(width, height);
                foreach (var layer in hands) Composite(handMask, layer, layer.ActualState!, worldDirection, garmentMatrix);
                using var coverage = new Image<Rgba32>(width, height);
                foreach (var layer in fabric)
                {
                    var rsi = layer.ActualState!;
                    for (var frame = 0; frame < rsi.DelayCount; frame++)
                        Composite(coverage, layer, rsi, worldDirection, garmentMatrix, frame);
                }
                var shapes = new List<ClothingBodyFitMap.Anatomy>();
                var contours = new List<ClothingBodyFitMap.Contour>();
                try
                {
                    foreach (var part in parts)
                    {
                        var shape = new Image<Rgba32>(width, height);
                        var anchor = new Image<Rgba32>(width, height);
                        shapes.Add(new(shape, anchor, PartialCoverage: partialCoverage));
                        if (part.Kind == "breasts" && worldDirection == (int) RsiDirection.South)
                            contours.Add(new ClothingBodyFitMap.Contour(shape));
                        for (var i = 0; i < part.Layers.Count; i++)
                        {
                            Composite(shape, part.Layers[i], part.Shapes[i], worldDirection, garmentMatrix);
                            Composite(anchor, part.Layers[i], part.Anchors[i], worldDirection, garmentMatrix);
                        }
                    }
                    var displaced = displacement?.ActualState is { } displacementState
                        ? Read(displacementState, DirectionFor(displacement!, displacementState, worldDirection), 0) : null;
                    // Nebula: side views keep the original garment. There the arm hangs in front of the torso, and a
                    // sleeve pulled forward with the chest would leave the hand and held items floating over it.
                    var sideView = worldDirection is (int) RsiDirection.East or (int) RsiDirection.West;
                    using var fitted = sideView ? null
                        : ClothingBodyFitMap.Build(skin, shapes, coverage, displaced, padding, hands: handMask, contours: contours);
                    changed |= fitted != null;
                    using var identity = fitted == null ? ClothingBodyFitMap.Build(skin, [], coverage, displaced, padding, true) : null;
                    var map = fitted ?? identity;
                    if (map == null) continue;
                    var pixels = map.GetPixelSpan();
                    var atlasPixels = atlas.GetPixelSpan();
                    for (var y = 0; y < map.Height; y++)
                    for (var x = 0; x < map.Width; x++)
                        atlasPixels[(direction * map.Height + y) * atlas.Width + x] = pixels[y * map.Width + x];
                }
                finally
                {
                    foreach (var anatomy in shapes) { anatomy.Shape.Dispose(); anatomy.Anchor.Dispose(); }
                }
            }
            if (!changed) return new Map(null, Vector2.One);
            var texture = (OwnedTexture) Texture.LoadFromImage(atlas, "clothing-body-fit", new TextureLoadParameters
            { Srgb = false, SampleParameters = new TextureSampleParameters { Filter = false } });
            return new Map(texture, new Vector2((width + padding * 2f) / width, (height + padding * 2f) / height));
        }
        finally
        {
            foreach (var image in frames.Values) image.Dispose();
        }

        Image<Rgba32> Read(RSI.State rsi, int direction, int frame)
        {
            if (frames.TryGetValue((rsi, direction, frame), out var image)) return image;
            image = TattooSpriteFrames.Read(rsi, direction, frame);
            frames.Add((rsi, direction, frame), image);
            return image;
        }

        void Composite(Image<Rgba32> output, SpriteComponent.Layer layer, RSI.State rsi, int worldDirection, Matrix3x2 targetMatrix,
            int frame = 0)
        {
            var direction = DirectionFor(layer, rsi, worldDirection);
            var image = Read(rsi, direction, frame);
            var matrixDirection = rsi.RsiDirections == RsiDirectionType.Dir1 ? RsiDirection.South :
                rsi.RsiDirections == RsiDirectionType.Dir4 ? ((RsiDirection) worldDirection).RoundToCardinal() : (RsiDirection) worldDirection;
            layer.GetLayerDrawMatrix(matrixDirection, out var matrix);
            if (!Matrix3x2.Invert(matrix, out var inverse)) return;
            var relative = targetMatrix * inverse;
            var pixels = image.GetPixelSpan();
            var outputPixels = output.GetPixelSpan();
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var p = Vector2.Transform(new Vector2((x + .5f - width / 2f) / EyeManager.PixelsPerMeter,
                    (height / 2f - y - .5f) / EyeManager.PixelsPerMeter), relative);
                var sx = (int) MathF.Floor(p.X * EyeManager.PixelsPerMeter + image.Width / 2f);
                var sy = (int) MathF.Floor(image.Height / 2f - p.Y * EyeManager.PixelsPerMeter);
                if (sx >= 0 && sy >= 0 && sx < image.Width && sy < image.Height && pixels[sy * image.Width + sx].A >= 128)
                    outputPixels[y * output.Width + x] = new Rgba32(255, 255, 255, 255);
            }
        }
    }

    private static int DirectionFor(SpriteComponent.Layer layer, RSI.State state, int worldDirection)
    {
        if (state.RsiDirections == RsiDirectionType.Dir1) return 0;
        var direction = (RsiDirection) worldDirection;
        if (state.RsiDirections == RsiDirectionType.Dir4) direction = DirExt.RoundToCardinal(direction);
        return (int) direction.OffsetRsiDir(layer.DirOffset);
    }

    public void ClearSlot(EntityUid uid, string slot)
    {
        if (!_fits.TryGetValue(uid, out var fits)) return;
        TryComp<SpriteComponent>(uid, out var sprite);
        for (var i = fits.Count - 1; i >= 0; i--)
        {
            var fit = fits[i];
            if (fit.Slot != slot) continue;
            if (sprite != null)
            {
                if (sprite.LayerMapTryGet(fit.Helper, out var helper)) _sprites.RemoveLayer((uid, sprite), helper);
                if (sprite.LayerMapTryGet(fit.Key, out var index) && ReferenceEquals(sprite[index], fit.Layer))
                {
                    sprite.LayerSetScale(index, fit.Scale);
                    fit.Layer.Shader = fit.OriginalShader;
                    fit.Layer.ShaderPrototype = fit.OriginalShaderId;
                    if (fit.Displacement != null) fit.Displacement.Visible = fit.DisplacementVisible;
                }
            }
            fit.Revealed.Remove(fit.Helper);
            fit.Shader.Dispose();
            fit.Map.Users--;
            fit.Map.LastUse = ++_lastUse;
            fits.RemoveAt(i);
        }
        if (fits.Count == 0) _fits.Remove(uid);
        TrimCache();
    }

    private void Clear(EntityUid uid)
    {
        if (!_fits.TryGetValue(uid, out var fits)) return;
        foreach (var slot in fits.Select(f => f.Slot).Distinct().ToArray()) ClearSlot(uid, slot);
        TrimCache();
    }

    private void TrimCache()
    {
        if (_maps.Count <= IdleCacheLimit) return;
        foreach (var pair in _maps.Where(p => p.Value.Users == 0).OrderBy(p => p.Value.LastUse)
                     .Take(_maps.Count - IdleCacheLimit).ToArray())
        {
            pair.Value.Texture?.Dispose();
            _maps.Remove(pair.Key);
        }
    }

    public override void Shutdown()
    {
        EntityManager.ComponentRemoved -= OnComponentRemoved;
        foreach (var uid in _fits.Keys.ToArray()) Clear(uid);
        foreach (var map in _maps.Values) map.Texture?.Dispose();
        _maps.Clear();
        base.Shutdown();
    }
}
