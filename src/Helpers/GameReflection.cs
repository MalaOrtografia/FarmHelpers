using System;
using System.Reflection;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;

namespace HectorMods.FarmHelpers.Helpers
{
    /// <summary>
    /// v0.6.0: small reflection bridge for two game internals whose
    /// exact member shape we do not want to hard-depend on at
    /// compile time (animal-door state/toggle on Building, and the
    /// watered flag on the Pet Bowl building). Everything is
    /// best-effort with logging: if a member is not found the
    /// helper simply does not perform that action instead of
    /// crashing or failing to compile against the reference
    /// assemblies. All other game APIs in this mod are called
    /// directly.
    /// </summary>
    internal static class GameReflection
    {
        private const BindingFlags Flags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>Read a bool stored directly or in a NetBool-like wrapper (.Value).</summary>
        public static bool TryGetBool(object target, string[] names, out bool value)
        {
            value = false;
            if (target == null)
                return false;
            foreach (string name in names)
            {
                object raw = GetMemberValue(target, name);
                if (raw is bool b)
                {
                    value = b;
                    return true;
                }
                if (raw != null)
                {
                    PropertyInfo valueProp = raw.GetType().GetProperty("Value", Flags);
                    if (valueProp != null && valueProp.GetValue(raw) is bool wrapped)
                    {
                        value = wrapped;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Write a bool stored directly or in a NetBool-like wrapper (.Value).</summary>
        public static bool TrySetBool(object target, string[] names, bool value)
        {
            if (target == null)
                return false;
            foreach (string name in names)
            {
                FieldInfo field = target.GetType().GetField(name, Flags);
                if (field != null)
                {
                    if (field.FieldType == typeof(bool))
                    {
                        field.SetValue(target, value);
                        return true;
                    }
                    object wrapper = field.GetValue(target);
                    if (wrapper != null && TrySetWrapperValue(wrapper, value))
                        return true;
                    continue;
                }
                PropertyInfo prop = target.GetType().GetProperty(name, Flags);
                if (prop != null)
                {
                    if (prop.PropertyType == typeof(bool) && prop.CanWrite)
                    {
                        prop.SetValue(target, value);
                        return true;
                    }
                    object wrapper = prop.GetValue(target);
                    if (wrapper != null && TrySetWrapperValue(wrapper, value))
                        return true;
                }
            }
            return false;
        }

        private static bool TrySetWrapperValue(object wrapper, bool value)
        {
            PropertyInfo valueProp = wrapper.GetType().GetProperty("Value", Flags);
            if (valueProp == null || !valueProp.CanWrite
                || valueProp.PropertyType != typeof(bool))
                return false;
            valueProp.SetValue(wrapper, value);
            return true;
        }

        private static object GetMemberValue(object target, string name)
        {
            FieldInfo field = target.GetType().GetField(name, Flags);
            if (field != null)
                return field.GetValue(target);
            PropertyInfo prop = target.GetType().GetProperty(name, Flags);
            if (prop != null && prop.CanRead)
                return prop.GetValue(target);
            return null;
        }

        private static readonly string[] AnimalDoorStateNames =
            { "animalDoorOpen", "AnimalDoorOpen", "animalDoorOpened" };

        /// <summary>Is this building's animal door open? known=false if the state member was not found.</summary>
        public static bool IsAnimalDoorOpen(Building building, out bool known)
        {
            known = TryGetBool(building, AnimalDoorStateNames, out bool open);
            return open;
        }

        /// <summary>
        /// Open or close a building's animal door. Prefers the
        /// game's own toggle method (animation + sound) when the
        /// current state differs; falls back to setting the state
        /// flag directly. Returns true if the door ends in the
        /// requested state (or was already there).
        /// </summary>
        public static bool SetAnimalDoor(Building building, bool open, IMonitor monitor)
        {
            if (building == null)
                return false;
            string label = building.buildingType.Value;
            try
            {
                bool known = TryGetBool(building, AnimalDoorStateNames, out bool isOpen);
                if (known && isOpen == open)
                {
                    monitor.Log($"Valentina: {label} animal door already {(open ? "open" : "closed")}.", LogLevel.Info);
                    return true;
                }
                if (known)
                {
                    // State differs: use the vanilla toggle if present.
                    MethodInfo toggle = building.GetType().GetMethod("toggleAnimalDoor", Flags)
                        ?? building.GetType().GetMethod("ToggleAnimalDoor", Flags);
                    if (toggle != null)
                    {
                        var parameters = toggle.GetParameters();
                        object[] args = new object[parameters.Length];
                        for (int i = 0; i < parameters.Length; i++)
                        {
                            Type t = parameters[i].ParameterType;
                            args[i] = t == typeof(bool) ? (object)true
                                : t == typeof(Farmer) ? Game1.player
                                : parameters[i].HasDefaultValue ? parameters[i].DefaultValue
                                : null;
                        }
                        toggle.Invoke(building, args);
                        if (TryGetBool(building, AnimalDoorStateNames, out bool after)
                            && after == open)
                        {
                            monitor.Log($"Valentina {(open ? "opened" : "closed")} the {label} animal door.", LogLevel.Info);
                            return true;
                        }
                        monitor.Log($"Valentina: toggleAnimalDoor on {label} did not leave the door {(open ? "open" : "closed")}; setting the state directly.", LogLevel.Warn);
                    }
                }
                if (TrySetBool(building, AnimalDoorStateNames, open))
                {
                    monitor.Log($"Valentina {(open ? "opened" : "closed")} the {label} animal door (state set directly).", LogLevel.Info);
                    return true;
                }
                monitor.Log($"Valentina: could not find the animal-door state/toggle on {label}; door left as it was.", LogLevel.Warn);
                return false;
            }
            catch (Exception ex)
            {
                monitor.Log($"Valentina: animal door on {label} failed ({ex.GetType().Name}: {ex.Message}); continuing.", LogLevel.Warn);
                return false;
            }
        }

        private static readonly string[] PetBowlWateredNames =
            { "watered", "isWatered", "Watered", "IsWatered", "bowlWatered" };

        /// <summary>Fill a Pet Bowl building with water. Returns true if the watered flag was set (or already set).</summary>
        public static bool FillPetBowl(Building building, IMonitor monitor)
        {
            if (building == null)
                return false;
            try
            {
                if (TryGetBool(building, PetBowlWateredNames, out bool already) && already)
                {
                    monitor.Log("Gustavo: the pet's water bowl was already full.", LogLevel.Info);
                    return true;
                }
                if (TrySetBool(building, PetBowlWateredNames, true))
                {
                    monitor.Log("Gustavo filled the pet's water bowl.", LogLevel.Info);
                    return true;
                }
                monitor.Log("Gustavo: could not find the pet bowl's watered flag; bowl left as it was.", LogLevel.Warn);
                return false;
            }
            catch (Exception ex)
            {
                monitor.Log($"Gustavo: filling the pet bowl failed ({ex.GetType().Name}: {ex.Message}); continuing.", LogLevel.Warn);
                return false;
            }
        }
    }
}
