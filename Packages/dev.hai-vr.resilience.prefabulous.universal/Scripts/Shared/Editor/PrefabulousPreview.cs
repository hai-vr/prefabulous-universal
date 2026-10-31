#if PREFABULOUS_UNIVERSAL_NDMF_PREVIEW_SUPPORTED
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using nadena.dev.ndmf.runtime;
using Prefabulous.Universal.Common.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Prefabulous.Universal.Shared.Editor
{
    /// <summary>
    /// Data attached to each preview RenderGroup. Two groups are equal only if the serialized settings
    /// of every relevant component are equal, so editing a component re-instantiates the preview node.
    /// </summary>
    internal sealed class PrefabulousPreviewData
    {
        internal readonly Component[] components;
        internal readonly string key;

        // Equality is by serialized settings only. NDMF uses it to decide whether a preview node must be rebuilt.
        public override bool Equals(object obj) => obj is PrefabulousPreviewData other && other.key == key;
        public override int GetHashCode() => key.GetHashCode();

        internal PrefabulousPreviewData(Component[] components, string key)
        {
            this.components = components;
            this.key = key;
        }
    }

    /// <summary>
    /// Holds the result of an operation for each proxy renderer, re-applies it on every frame,
    /// and destroys the objects (meshes, helper transforms) it created when the node is disposed.
    /// </summary>
    internal sealed class PrefabulousPreviewNode : IRenderFilterNode
    {
        private readonly List<Object> _owned = new List<Object>();
        private readonly Dictionary<Renderer, Mesh> _meshes = new Dictionary<Renderer, Mesh>();
        private readonly Dictionary<Renderer, (int baseLength, Transform[] appended)> _appendedBones = new Dictionary<Renderer, (int, Transform[])>();
        public RenderAspects WhatChanged { get; internal set; }

        internal void Own(Object obj)
        {
            if (obj != null) _owned.Add(obj);
        }

        /// <summary>
        /// Records the state of the proxy after the operation ran, so that OnFrame can restore it.
        /// NDMF copies the original renderer onto the proxy at the start of every frame (mesh and bones included),
        /// which undoes anything that was only done during Instantiate.
        /// </summary>
        internal void Capture(Renderer original, Renderer proxy, Mesh meshBefore, Transform[] bonesBefore)
        {
            var meshAfter = GetMesh(proxy);
            if (meshAfter != null && meshAfter != meshBefore)
            {
                _meshes[original] = meshAfter;
            }

            if (proxy is SkinnedMeshRenderer smr && bonesBefore != null)
            {
                var bonesAfter = smr.bones;
                if (bonesAfter.Length > bonesBefore.Length)
                {
                    _appendedBones[original] = (bonesBefore.Length, bonesAfter.Skip(bonesBefore.Length).ToArray());
                }
            }
        }

        public void OnFrame(Renderer original, Renderer proxy)
        {
            if (_meshes.TryGetValue(original, out var mesh))
            {
                if (proxy is SkinnedMeshRenderer smr)
                {
                    if (smr.sharedMesh != mesh) smr.sharedMesh = mesh;
                }
                else if (proxy.TryGetComponent<MeshFilter>(out var mf))
                {
                    if (mf.sharedMesh != mesh) mf.sharedMesh = mesh;
                }
            }

            if (proxy is SkinnedMeshRenderer skinned && _appendedBones.TryGetValue(original, out var appended))
            {
                // Only append to the bones array; other bones may have been swapped for shadow bones by NDMF.
                var bones = skinned.bones;
                if (bones.Length == appended.baseLength)
                {
                    skinned.bones = bones.Concat(appended.appended).ToArray();
                }
            }
        }

        internal static Mesh GetMesh(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer smr) return smr.sharedMesh;
            if (renderer != null && renderer.TryGetComponent<MeshFilter>(out var mf)) return mf.sharedMesh;
            return null;
        }

        public void Dispose()
        {
            foreach (var obj in _owned)
            {
                if (obj != null) Object.DestroyImmediate(obj);
            }
            _owned.Clear();
        }
    }

    /// <summary>
    /// Base class: one RenderGroup per targeted renderer, so that each Prefabulous operation is applied to the proxy exactly like the build step does.
    /// </summary>
    internal abstract class PrefabulousPreviewFilter<TComponent> : IRenderFilter where TComponent : Component
    {
        /// <summary>Renderers of this avatar that the components may affect. Must be cheap.</summary>
        protected abstract IEnumerable<Renderer> FindTargets(ComputeContext ctx, Transform avatarRoot, TComponent[] components);

        /// <summary>Applies the operation to the proxy. Must call node.Own() on every object it creates.</summary>
        protected abstract void Apply(Renderer original, Renderer proxy, TComponent[] components, PrefabulousPreviewNode node, ComputeContext ctx);

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext ctx)
        {
            var groups = ImmutableList.CreateBuilder<RenderGroup>();

            var byAvatar = ctx.GetComponentsByType<TComponent>()
                .Select(comp =>
                {
                    // Enumerate it: the path is only observed once the enumeration is consumed.
                    ctx.ObservePath(comp.transform).ToList();
                    return (comp, root: RuntimeUtil.FindAvatarInParents(comp.transform));
                })
                .Where(pair => pair.root != null)
                .GroupBy(pair => pair.root);

            foreach (var avatar in byAvatar)
            {
                var components = avatar.Select(pair => pair.comp).ToArray();
                // Serialize every component so that any edit changes the key.
                var key = string.Join("\n", components.Select(comp => ctx.Observe(comp, c => JsonUtility.ToJson(c))));
                var data = new PrefabulousPreviewData(components, key);

                foreach (var target in FindTargets(ctx, avatar.Key, components).Distinct())
                {
                    if (target == null) continue;
                    // WithData(T) is obsolete in recent NDMF versions, but it is the only overload that exists in older ones.
#pragma warning disable CS0618
                    groups.Add(RenderGroup.For(target).WithData(data));
#pragma warning restore CS0618
                }
            }

            return groups.ToImmutable();
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs, ComputeContext context)
        {
            var components = group.GetData<PrefabulousPreviewData>().components.OfType<TComponent>().ToArray();
            var node = new PrefabulousPreviewNode();
            try
            {
                foreach (var (original, proxy) in proxyPairs)
                {
                    var meshBefore = PrefabulousPreviewNode.GetMesh(proxy);
                    var bonesBefore = proxy is SkinnedMeshRenderer smr ? smr.bones : null;
                    Apply(original, proxy, components, node, context);
                    node.Capture(original, proxy, meshBefore, bonesBefore);
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                node.Dispose();
                throw;
            }
            return Task.FromResult<IRenderFilterNode>(node);
        }

        protected static IEnumerable<SkinnedMeshRenderer> SmrsWithBlendShapes(ComputeContext ctx, Transform avatarRoot)
        {
            return ctx.GetComponentsInChildren<SkinnedMeshRenderer>(avatarRoot.gameObject, true)
                .Where(smr => ctx.Observe(smr, s => s.sharedMesh != null && s.sharedMesh.blendShapeCount > 0));
        }

        /// <summary>Runs a mesh-replacing operation on a proxy SMR and takes ownership of the new mesh.</summary>
        protected static void ReplaceMeshOnSmr(SkinnedMeshRenderer proxy, PrefabulousPreviewNode node, Func<bool> operation)
        {
            var before = proxy.sharedMesh;
            if (operation() && proxy.sharedMesh != before)
            {
                node.Own(proxy.sharedMesh);
                node.WhatChanged |= RenderAspects.Mesh | RenderAspects.Shapes;
            }
        }
    }

    internal class PrefabulousRecalculateNormalsPreview : PrefabulousPreviewFilter<PrefabulousRecalculateNormals>
    {
        protected override IEnumerable<Renderer> FindTargets(ComputeContext ctx, Transform avatarRoot, PrefabulousRecalculateNormals[] components)
            => SmrsWithBlendShapes(ctx, avatarRoot);

        protected override void Apply(Renderer original, Renderer proxy, PrefabulousRecalculateNormals[] components, PrefabulousPreviewNode node, ComputeContext ctx)
        {
            if (!(original is SkinnedMeshRenderer originalSmr) || !(proxy is SkinnedMeshRenderer proxySmr)) return;
            ReplaceMeshOnSmr(proxySmr, node, () => PrefabulousRecalculateNormalsPlugin.ApplyTo(originalSmr, proxySmr, components, false));
        }
    }

    internal class PrefabulousDeletePolygonsPreview : PrefabulousPreviewFilter<PrefabulousDeletePolygons>
    {
        protected override IEnumerable<Renderer> FindTargets(ComputeContext ctx, Transform avatarRoot, PrefabulousDeletePolygons[] components)
            => SmrsWithBlendShapes(ctx, avatarRoot);

        protected override void Apply(Renderer original, Renderer proxy, PrefabulousDeletePolygons[] components, PrefabulousPreviewNode node, ComputeContext ctx)
        {
            if (!(original is SkinnedMeshRenderer originalSmr) || !(proxy is SkinnedMeshRenderer proxySmr)) return;
            ReplaceMeshOnSmr(proxySmr, node, () => PrefabulousDeletePolygonsPlugin.ApplyTo(originalSmr, proxySmr, components, false));
        }
    }

    internal class PrefabulousAssignUVTilePreview : PrefabulousPreviewFilter<PrefabulousAssignUVTile>
    {
        protected override IEnumerable<Renderer> FindTargets(ComputeContext ctx, Transform avatarRoot, PrefabulousAssignUVTile[] components)
        {
            var entire = components
                .Where(tile => tile.mode == PrefabulousAssignUVTile.AssignMode.EntireMesh)
                .SelectMany(tile => tile.entireMeshes ?? Array.Empty<Renderer>())
                .Where(renderer => renderer != null);
            var blendShapeMode = components.Any(tile => tile.mode == PrefabulousAssignUVTile.AssignMode.BlendShapes)
                ? SmrsWithBlendShapes(ctx, avatarRoot).Cast<Renderer>()
                : Enumerable.Empty<Renderer>();
            return entire.Concat(blendShapeMode);
        }

        protected override void Apply(Renderer original, Renderer proxy, PrefabulousAssignUVTile[] components, PrefabulousPreviewNode node, ComputeContext ctx)
        {
            // Same order as the build: entire-mesh components first, then blendshape components.
            foreach (var tile in components.Where(tile => tile.mode == PrefabulousAssignUVTile.AssignMode.EntireMesh && tile.entireMeshes != null && tile.entireMeshes.Contains(original)))
            {
                if (proxy is SkinnedMeshRenderer smr)
                {
                    ReplaceMeshOnSmr(smr, node, () => PrefabulousAssignUVTilePlugin.ApplyEntireMesh(smr, tile));
                }
                else if (proxy is MeshRenderer mr && mr.GetComponent<MeshFilter>() is MeshFilter mf)
                {
                    var before = mf.sharedMesh;
                    if (PrefabulousAssignUVTilePlugin.ApplyEntireMesh(mr, tile) && mf.sharedMesh != before)
                    {
                        node.Own(mf.sharedMesh);
                        node.WhatChanged |= RenderAspects.Mesh;
                    }
                }
            }

            if (original is SkinnedMeshRenderer originalSmr && proxy is SkinnedMeshRenderer proxySmr)
            {
                var blendShapeTiles = components.Where(tile => tile.mode == PrefabulousAssignUVTile.AssignMode.BlendShapes).ToArray();
                if (blendShapeTiles.Length > 0)
                {
                    ReplaceMeshOnSmr(proxySmr, node, () => PrefabulousAssignUVTilePlugin.ApplyBlendshapes(originalSmr, proxySmr, blendShapeTiles));
                }
            }
        }
    }

#if PREFABULOUS_UNIVERSAL_NDMF_SHADOW_BONES_SUPPORTED
    // Requires the ShadowBoneManager, which was introduced in NDMF 1.15.0-beta.0.
    internal class PrefabulousGenerateTwistBonesPreview : PrefabulousPreviewFilter<PrefabulousGenerateTwistBones>
    {
        protected override IEnumerable<Renderer> FindTargets(ComputeContext ctx, Transform avatarRoot, PrefabulousGenerateTwistBones[] components)
        {
            var animator = ctx.GetComponent<Animator>(avatarRoot.gameObject);
            if (animator == null) return Enumerable.Empty<Renderer>();

            var lowers = PrefabulousGenerateTwistBonesPlugin.BuildDefinitions(components, animator)
                .Select(tb => tb.lower)
                .Where(lower => lower != null)
                .ToArray();
            return ctx.GetComponentsInChildren<SkinnedMeshRenderer>(avatarRoot.gameObject, true)
                .Where(smr => ctx.Observe(smr, s => s.sharedMesh != null && s.bones.Any(bone => lowers.Contains(bone))));
        }

        protected override void Apply(Renderer original, Renderer proxy, PrefabulousGenerateTwistBones[] components, PrefabulousPreviewNode node, ComputeContext ctx)
        {
            if (!(proxy is SkinnedMeshRenderer smr)) return;
            var animator = original.GetComponentInParent<Animator>();
            if (animator == null) return;

            // All phases are merged in the preview.
            var definitions = PrefabulousGenerateTwistBonesPlugin.BuildDefinitions(components, animator);
            var exclude = PrefabulousGenerateTwistBonesPlugin.GetExcludedBlendshapes(components);
            var shadowBones = PreviewContext.Instance.ShadowBoneManager;

            foreach (var tb in definitions)
            {
                if (tb.lower == null || tb.upper == null || tb.tip == null) continue;
                // The mesh data is computed while the proxy still references the original bones.
                if (!smr.bones.Contains(tb.lower)) continue;

                if (!PrefabulousGenerateTwistBonesPlugin.ProcessMeshData(tb, smr.sharedMesh, new[] { smr }, exclude)) continue;
                node.Own(smr.sharedMesh);

                // Asking for the shadow bones also swaps them into the proxy's bones array.
                var shadowLower = shadowBones.GetBone(tb.lower);
                var shadowUpper = shadowBones.GetBone(tb.upper);
                var shadowTip = shadowBones.GetBone(tb.tip);

                var twist = new GameObject($"Z{tb.lower.name}Twist") { hideFlags = HideFlags.HideAndDontSave };
                twist.transform.SetParent(shadowLower, false);
                node.Own(twist);

                if (tb.createConstraint)
                {
                    var upSuggestion = new GameObject($"Z{tb.lower.name}TwistUpSuggestion") { hideFlags = HideFlags.HideAndDontSave };
                    upSuggestion.transform.SetParent(shadowUpper, false);
                    upSuggestion.transform.position = shadowUpper.position + tb.upperUpSuggestion * 0.2f * Vector3.Distance(shadowUpper.position, shadowLower.position);
                    node.Own(upSuggestion);

                    var aim = twist.AddComponent<UnityEngine.Animations.AimConstraint>();
                    aim.upVector = twist.transform.InverseTransformDirection(tb.lowerUpSuggestion).normalized;
                    aim.aimVector = twist.transform.InverseTransformDirection(shadowTip.position - shadowLower.position).normalized;
                    aim.worldUpType = UnityEngine.Animations.AimConstraint.WorldUpType.ObjectUp;
                    aim.worldUpObject = upSuggestion.transform;
                    aim.AddSource(new UnityEngine.Animations.ConstraintSource { weight = 1f, sourceTransform = shadowTip });
                    aim.constraintActive = true;
                }

                smr.bones = smr.bones.Concat(new[] { twist.transform }).ToArray();
                node.WhatChanged |= RenderAspects.Mesh | RenderAspects.Shapes;
            }
        }
    }
#endif
}
#endif
