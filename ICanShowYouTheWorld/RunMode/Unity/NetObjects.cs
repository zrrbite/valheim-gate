using System;
using UnityEngine;

namespace ICanShowYouTheWorld.RunMode
{
    /// <summary>
    /// Destroys a GameObject the way the game destroys a networked one.
    /// </summary>
    /// <remarks>
    /// A GameObject with a <see cref="ZNetView"/> registers with <c>ZNetScene</c> in its Awake
    /// (<c>AddInstance</c>), and <c>ZNetView.OnDestroy</c> does NOT unregister it. A plain
    /// <c>UnityEngine.Object.Destroy</c> therefore leaves a dead view in <c>ZNetScene.m_instances</c>
    /// with its ZDO still alive. The first frame that ZDO is outside the active area,
    /// <c>ZNetScene.RemoveObjects</c> resets the ZDO on the dead view and then throws on its
    /// <c>gameObject</c> before it can drop the entry - and from then on it throws every frame on the
    /// null ZDO, so nothing loads or unloads until the world is reloaded.
    ///
    /// Found on 2026-11-01 (Valheim 1.0.21, the first Húskarl/Hunter session on Windows): a dev
    /// weather change and a clock push into evening dismissed Thjalfi and the thane within ten
    /// seconds, and the log then filled with ten thousand NullReferenceExceptions from
    /// <c>ZNetScene.Update</c>.
    ///
    /// <c>ZNetScene.Destroy</c> resets the view, removes the entry, destroys the ZDO if this client
    /// owns it, and only then destroys the object. An object with no view goes the plain way, which
    /// is what <c>ZNetScene.Destroy</c> itself does for one.
    /// </remarks>
    internal static class NetObjects
    {
        public static void Destroy(GameObject go)
        {
            if (go == null) return;   // Unity's ==: already gone, nothing to take down

            try
            {
                var scene = ZNetScene.instance;
                if (scene != null && go.GetComponent<ZNetView>() != null)
                {
                    scene.Destroy(go);
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ICanShowYouTheWorld] NetObjects.Destroy fell back to a plain destroy: " + ex.Message);
            }

            UnityEngine.Object.Destroy(go);
        }
    }
}
