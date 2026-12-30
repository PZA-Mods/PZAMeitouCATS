// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Click sounds while picking (the user, 2026-11-29: "when clicking the selections for it, I would really like it to have 'click' sounds"). The
// game's own interface sounds, the ones Meitou plays for its HUD and windows: PlayerInterface.InterfaceSounds.Sound(name, ...) (internal, found
// by name). Selecting a part clicks, queueing it tabs, Play confirms, Undo undoes, Close closes. Setting "Click sounds" (On by default).
// Host thread only (the overlay's clicks run there). Without the method (an older or newer Meitou that renamed it): no sound, one log line.
using System.Reflection;

namespace PZA.Cats.Meitou;

public static class UiClick
{
    /// <summary>The sounds, by what happened (names Meitou itself posts).</summary>
    public const string Select = "General_Click", Queue = "Tab", Play = "Building_Confirm", Undo = "Building_Undo", Close = "Tech_Close";

    static Type? s_piType;
    static PropertyInfo? s_sounds;
    static MethodInfo? s_sound;
    static bool s_bad;

    /// <summary>Plays <paramref name="name"/> through the game's interface sounds for <paramref name="player"/> (the PlayerInterface).</summary>
    public static void Sound(object? player, string name, bool force = false)
    {
        if (!force && PickTime.Settings.ClickSounds == "Off" || player is null || s_bad) return;
        try
        {
            if (!ReferenceEquals(s_piType, player.GetType()))
            {
                s_piType = player.GetType();
                s_sounds = s_piType.GetProperty("InterfaceSounds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var t = s_sounds?.PropertyType;
                s_sound = t?.GetMethod("Sound", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    [typeof(string), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(string)]);
                if (s_sounds is null || s_sound is null)
                {
                    s_bad = true;
                    Log.Line("click sounds: this Meitou has no PlayerInterface.InterfaceSounds.Sound(name, ...): picking stays silent");
                    return;
                }
            }
            if (s_sounds!.GetValue(player) is { } sounds)
            {
                s_sound!.Invoke(sounds, [name, null, null, false, null, null]);
                Counters.Add("sound." + name);
            }
        }
        catch (Exception e)
        {
            s_bad = true;
            Counters.Add("error.sound");
            Log.Line("click sounds off (error): " + e.GetType().Name);
        }
    }

    /// <summary>Whether this Meitou's PlayerInterface type has the sound door (the offline check).</summary>
    public static bool Resolves(Type playerInterface)
    {
        var p = playerInterface.GetProperty("InterfaceSounds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return p?.PropertyType.GetMethod("Sound", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(string), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(string)]) is not null;
    }
}
