// PZA's CATS for Meitou: bone-locked world-space anchors for body-part plaques. Author: PZA. Licence: GPLv3 or later.
// Reads Meitou's live drawn skeleton via GameHost.ActiveCharacters.BonePosition(GameHost.Characters.DrawKey(id), boneName)
// (found lazily through reflection from PlayerInterface.StealthView.DrawnHead so PZACats.Meitou.dll stays compiled against 0.20.1).
// Falls back seamlessly to OverlayCore.Anchor(pos, yaw, part) for animals, non-Bip01 rigs, off-screen LODs, or older Meitou builds.
using System.Numerics;
using System.Reflection;
using Meitou.Simulation;

namespace PZA.Cats.Meitou;

public static class BoneAnchors
{
    static readonly Dictionary<string, string[]> PartBones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Head"]      = ["Bip01 Head", "Bip01 Neck"],
        ["Chest"]     = ["Bip01 Spine2", "Bip01 Spine1"],
        ["Stomach"]   = ["Bip01 Spine", "Bip01 Pelvis"],
        ["Left Arm"]  = ["Bip01 L Forearm", "Bip01 L UpperArm"],
        ["Right Arm"] = ["Bip01 R Forearm", "Bip01 R UpperArm"],
        ["Left Leg"]  = ["Bip01 L Calf", "Bip01 L Thigh"],
        ["Right Leg"] = ["Bip01 R Calf", "Bip01 R Thigh"],
    };

    static object? s_boundPlayer;
    static object? s_host;
    static PropertyInfo? s_activeChars;
    static FieldInfo? s_hostChars;
    static MethodInfo? s_drawKey;
    static MethodInfo? s_bonePos;
    static bool s_ready;

    /// <summary>Returns the live drawn bone position for <paramref name="part"/> on <paramref name="id"/>, or falls back to body-proportion anchor.</summary>
    public static Vector3 PartAt(object? player, CharacterId id, Vector3 fallbackPos, float fallbackYaw, string part)
    {
        if (TryBone(player, id, part, out var pos)) return pos;
        return OverlayCore.Anchor(fallbackPos, fallbackYaw, part);
    }

    /// <summary>Attempts to read the live world-space bone position for <paramref name="part"/> on <paramref name="id"/>.</summary>
    public static bool TryBone(object? player, CharacterId id, string part, out Vector3 worldPos)
    {
        worldPos = default;
        if (player is null || id.IsNone || !PartBones.TryGetValue(part, out var bones)) return false;
        if (!EnsureBound(player)) return false;
        try
        {
            var chars = s_activeChars!.GetValue(s_host);
            var feed = s_hostChars!.GetValue(s_host);
            if (chars is null || feed is null) return false;
            if (s_drawKey!.Invoke(feed, [id]) is not long key) return false;
            if (s_bonePos is null)
            {
                s_bonePos = chars.GetType().GetMethod("BonePosition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(long), typeof(string)]);
                if (s_bonePos is null) { s_ready = false; return false; }
            }
            foreach (var bone in bones)
            {
                if (s_bonePos.Invoke(chars, [key, bone]) is Vector3 p
                    && float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)
                    && (p.X != 0 || p.Y != 0 || p.Z != 0))
                {
                    worldPos = p;
                    return true;
                }
            }
        }
        catch (Exception) { }
        return false;
    }

    static bool EnsureBound(object player)
    {
        if (ReferenceEquals(player, s_boundPlayer)) return s_ready;
        s_boundPlayer = player;
        s_ready = false;
        s_host = null;
        s_activeChars = null;
        s_hostChars = null;
        s_drawKey = null;
        s_bonePos = null;
        try
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var sv = player.GetType().GetProperty("StealthView", Any)?.GetValue(player);
            var dh = sv?.GetType().GetField("DrawnHead", Any)?.GetValue(sv) as Delegate
                  ?? sv?.GetType().GetProperty("DrawnHead", Any)?.GetValue(sv) as Delegate;
            var target = dh?.Target;
            if (target is null) return false;
            // Find the GameHost captured by the DrawnHead closure.
            object? host = null;
            foreach (var f in target.GetType().GetFields(Any))
            {
                var v = f.GetValue(target);
                if (v is not null && v.GetType().FullName == "Meitou.Game.GameHost") { host = v; break; }
            }
            if (host is null) return false;
            var ht = host.GetType();
            var ac = ht.GetProperty("ActiveCharacters", Any);
            var hc = ht.GetField("Characters", Any);
            var feed = hc?.GetValue(host);
            var dk = feed?.GetType().GetMethod("DrawKey", Any, [typeof(CharacterId)]);
            if (ac is null || hc is null || dk is null) return false;
            s_host = host;
            s_activeChars = ac;
            s_hostChars = hc;
            s_drawKey = dk;
            s_ready = true;
            Log.Line("overlay: bone-locked plaque anchors active (ActiveCharacters.BonePosition)");
            return true;
        }
        catch (Exception) { return false; }
    }
}
