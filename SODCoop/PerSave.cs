using System;
using System.Collections.Generic;

namespace SodCoop
{
    /// <summary>
    /// Collections that only make sense for the loaded city: ids, objects and "already sent" marks. Declare them with
    /// PerSave.New and they are emptied when another save or a new city starts loading. Use a plain "new" only for what
    /// does not depend on the save (presets, names, things already logged) or is tied to the connection instead.
    /// </summary>
    internal static class PerSave
    {
        static readonly List<Action> clears = new List<Action>();

        internal static T New<T>() where T : class, new()
        {
            var c = new T();
            clears.Add((Action)Delegate.CreateDelegate(typeof(Action), c, "Clear"));
            return c;
        }

        internal static void Clear() { foreach (var clear in clears) clear(); }
    }
}
