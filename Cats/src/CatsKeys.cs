// PZA's CATS for Meitou: rebindable hotkey on Settings > Controls. Author: PZA. Licence: GPLv3 or later.
// Uses Meitou's native ModContext.AddKeyAction (0.23.0+) via reflection so PZACats.Meitou.dll stays compiled against Meitou 0.20.1
// and falls back cleanly to fixed Shift+N on older releases. Saved by Meitou in meitou.user.json under modBindings.
using System.Collections;
using System.Reflection;
using Meitou.Game.Host.Input;
using Meitou.Modding;

namespace PZA.Cats.Meitou;

public static class CatsKeys
{
    /// <summary>Saved key action id (meitou.user.json, modBindings): never change it.</summary>
    public const string ActionName = "cats";
    /// <summary>Row label on Settings > Controls (Meitou appends [PZA's CATS]).</summary>
    public const string ActionLabel = "Called shots";

    /// <summary>True when Meitou registered the rebindable key action; false -> Overlay falls back to fixed Shift+N.</summary>
    public static bool Registered { get; private set; }

    static object? s_action;
    static PropertyInfo? s_keysProp;
    static MethodInfo? s_displayName;

    /// <summary>Registers the rebindable key action when this Meitou supports ModContext.AddKeyAction; otherwise logs the Shift+N fallback.</summary>
    public static void Install(ModContext context, Action onPressed)
    {
        Registered = false;
        s_action = null;
        try
        {
            var add = typeof(ModContext).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "AddKeyAction" && m.GetParameters().Length == 4);
            if (add is null)
            {
                Log.Line("hotkey: this Meitou lacks ModContext.AddKeyAction; staying on fixed Shift+N");
                return;
            }
            var ps = add.GetParameters();
            var handlerType = ps[2].ParameterType;                     // Action<ModKeyContext>
            var bindingType = ps[3].ParameterType.GetElementType();     // Binding
            if (!handlerType.IsGenericType || bindingType is null)
            {
                Log.Line("hotkey: ModContext.AddKeyAction has an unexpected signature; staying on fixed Shift+N");
                return;
            }
            var ctxType = handlerType.GetGenericArguments()[0];
            var modsType = bindingType.Assembly.GetType("Meitou.Game.Host.Input.KeyModifiers");
            var ofKey = bindingType.GetMethod("Of", BindingFlags.Static | BindingFlags.Public, [typeof(Key)]);
            var withMods = modsType is not null ? bindingType.GetMethod("With", BindingFlags.Instance | BindingFlags.Public, [modsType]) : null;
            if (modsType is null || ofKey is null || withMods is null)
            {
                Log.Line("hotkey: Binding / KeyModifiers not found; staying on fixed Shift+N");
                return;
            }
            object shiftMod = Enum.Parse(modsType, "Shift");
            object defBinding = withMods.Invoke(ofKey.Invoke(null, [Overlay.Letter]), [shiftMod])!;
            var defaults = Array.CreateInstance(bindingType, 1);
            defaults.SetValue(defBinding, 0);

            var makeHandler = typeof(CatsKeys).GetMethod(nameof(MakeHandler), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(ctxType);
            var handler = makeHandler.Invoke(null, [onPressed])!;

            s_action = add.Invoke(context, [ActionName, ActionLabel, handler, defaults]);
            if (s_action is null)
            {
                Log.Line("hotkey: AddKeyAction returned null; staying on fixed Shift+N");
                return;
            }
            s_keysProp = s_action.GetType().GetProperty("Keys", BindingFlags.Instance | BindingFlags.Public);
            s_displayName = bindingType.GetMethod("DisplayName", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
            Registered = true;
            Log.Line($"hotkey: '{ActionLabel}' registered on Settings > Controls (default {KeyLabel()})");
        }
        catch (Exception e)
        {
            Registered = false;
            s_action = null;
            var inner = e is TargetInvocationException ti && ti.InnerException is not null ? ti.InnerException : e;
            Log.Line($"hotkey: AddKeyAction unavailable ({inner.GetType().Name}: {inner.Message}); staying on fixed Shift+N");
        }
    }

    static Action<T> MakeHandler<T>(Action onPressed) => _ => onPressed();

    /// <summary>Human-readable label of the current binding (falls back to Shift+N).</summary>
    public static string KeyLabel()
    {
        if (s_action is null || s_keysProp is null || s_displayName is null) return "Shift+N";
        try
        {
            if (s_keysProp.GetValue(s_action) is not IEnumerable keys) return "Shift+N";
            var names = new List<string>();
            foreach (var b in keys)
                if (b is not null && s_displayName.Invoke(b, null) is string s && s.Length > 0) names.Add(s);
            return names.Count > 0 ? string.Join(" / ", names) : "Shift+N";
        }
        catch (Exception) { return "Shift+N"; }
    }
}
