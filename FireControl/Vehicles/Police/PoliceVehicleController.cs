// FireControl cockpit v1.3 – no redundant per-click panel scans; cached sprites; shortcuts remain synchronized.
#pragma warning disable CS8600, CS8603, CS8604, CS8618, CS8625

using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using BepInEx;
using BepInEx.Unity.Mono;
using UnityEngine;
using com.crenetic.Notruf2019.Game;
using com.crenetic.Notruf2019.Situation;
using com.crenetic.N2019Plugins.GameUnits;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace Notruf112ModMenu
{
    public partial class ModMenu : BaseUnityPlugin
    {
        // Hallentor-Fix: ausschließlich für den lokalen Avatar während einer Door/Gateway-Interaktion.
        // Fix ist im laufenden Spiel dauerhaft aktiv. Kein Eingriff in Toranimation oder andere KI.

        private sealed class FCVisualBackup
        {
            public MeshFilter Filter = null!;
            public Mesh? Mesh = null;
            public MeshRenderer? Renderer = null;
            public Material[]? Materials = null;
            public bool RendererEnabled = false;
        }
        private readonly List<FCVisualBackup> fcVisualBackups = new List<FCVisualBackup>();

        private static void FCCopyVisualTree(Transform source, Transform destination)
        {
            GameObject child = new GameObject(source.name);
            child.layer = destination.gameObject.layer;
            child.transform.SetParent(destination, false);
            child.transform.localPosition = source.localPosition;
            child.transform.localRotation = source.localRotation;
            child.transform.localScale = source.localScale;
            MeshFilter filter = source.GetComponent<MeshFilter>();
            MeshRenderer renderer = source.GetComponent<MeshRenderer>();
            if (filter != null && renderer != null && filter.sharedMesh != null)
            {
                child.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                MeshRenderer copied = child.AddComponent<MeshRenderer>();
                copied.sharedMaterials = renderer.sharedMaterials;
                copied.enabled = renderer.enabled;
                copied.shadowCastingMode = renderer.shadowCastingMode;
                copied.receiveShadows = renderer.receiveShadows;
            }
            foreach (Transform nested in source) FCCopyVisualTree(nested, child.transform);
            child.SetActive(source.gameObject.activeSelf);
        }

        private void FCMergeVisualTree(Transform source, Transform target, FCRealPoliceFlash entry)
        {
            // Gleiche Namen: Original-Transform behalten, damit Animation/LOD/Interaktion funktionieren.
            MeshFilter sourceFilter = source.GetComponent<MeshFilter>();
            MeshRenderer sourceRenderer = source.GetComponent<MeshRenderer>();
            if (sourceFilter != null && sourceRenderer != null && sourceFilter.sharedMesh != null)
            {
                MeshFilter targetFilter = target.GetComponent<MeshFilter>();
                MeshRenderer targetRenderer = target.GetComponent<MeshRenderer>();
                if (targetFilter != null && targetRenderer != null)
                {
                    // Originale Fahrzeugmeshes und -materialien niemals ersetzen.
                    // Das Notruf-112-Skinsystem verwaltet diese Renderer selbst.
                    // FireControl ergaenzt weiterhin fehlende Visuals und Lichtobjekte.
                }
                else if (targetFilter == null && targetRenderer == null)
                {
                    // Ein bisher leerer Anker darf neue visuelle Komponenten erhalten.
                    target.gameObject.AddComponent<MeshFilter>().sharedMesh = sourceFilter.sharedMesh;
                    MeshRenderer added = target.gameObject.AddComponent<MeshRenderer>();
                    added.sharedMaterials = sourceRenderer.sharedMaterials;
                    added.enabled = sourceRenderer.enabled;
                    entry.AddedComponents.Add(added);
                    entry.AddedComponents.Add(target.GetComponent<MeshFilter>());
                }
            }
            foreach (Transform sourceChild in source)
            {
                // Bestehende Tueren/LOD behalten. Nur einmal unter den Kindern suchen.
                Transform? targetChild = null;
                string wantedName = sourceChild.name.Trim();
                foreach (Transform child in target)
                    if (string.Equals(child.name.Trim(), wantedName, StringComparison.OrdinalIgnoreCase))
                    { targetChild = child; break; }
                if (targetChild != null)
                    FCMergeVisualTree(sourceChild, targetChild, entry);
                else
                {
                    FCCopyVisualTree(sourceChild, target);
                    Transform added = target.Find(sourceChild.name);
                    if (added != null) entry.Addons.Add(added.gameObject);
                    
                }
            }
        }

        // POL_FC Cockpit Controls v1: Matrix-Fix retained; independent rear-warning & new controls.
        // POL_FC-Frontblitzer direkt am echten, vom Spiel erzeugten Polizeifahrzeug.
        // Es wird KEIN zweites Car/NetworkObject erzeugt und die Fahrphysik bleibt original.
        private sealed class FCRealPoliceFlash
        {
            public Transform Root = null!;
            public Component Controller = null!;
            public int BlueMask;
            public bool RearWarningEnabled;
            public readonly List<Behaviour> RearWarningCurves = new List<Behaviour>();
            public readonly Dictionary<string, Component> CockpitButtons = new Dictionary<string, Component>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, SpriteRenderer> CockpitSprites = new Dictionary<string, SpriteRenderer>(StringComparer.OrdinalIgnoreCase);
            public bool HornLastKnown;
            public float NextCockpitSync;
            public bool BlueLastKnown;
            public bool HornVisualLastKnown;
            public readonly Dictionary<string, Sprite[]> CockpitSpritePairs = new Dictionary<string, Sprite[]>(StringComparer.OrdinalIgnoreCase);
            public int? MatrixLastBlueMask;
            public float MatrixNextInteractionCheck;
            public float MatrixNextMaskCheck;
            public PropertyInfo? MatrixBlueMaskProperty;
            public FieldInfo? MatrixBlueMaskField;
            public readonly List<Component> MatrixRegisteredButtons = new List<Component>();
            public float MatrixRepairUntil;
            // Revalidierung nur einmal nach Maskenwechsel statt mehrerer teurer Scans.
            public readonly Dictionary<Component, FCMatrixInteractionCache> MatrixInteractionCache =
                new Dictionary<Component, FCMatrixInteractionCache>();
            public SpriteRenderer? MatrixButtonRenderer;
            public Sprite? MatrixSpriteOff;
            public Sprite? MatrixSpriteOn;
            public Transform? MatrixRoot;
            public bool? MatrixLastEnabled;
            public Component? MatrixController;
            public Transform? MatrixPanel;
            public readonly List<Material> Materials = new List<Material>();
            public readonly Dictionary<Material, Color> OriginalEmissions = new Dictionary<Material, Color>();
            public readonly List<Light> Lights = new List<Light>();
            public readonly List<GameObject> Addons = new List<GameObject>();
            public readonly List<Component> AddedComponents = new List<Component>();
            public readonly Dictionary<string, Array> NativeOriginalGroups = new Dictionary<string, Array>();
            public readonly List<GameObject> NativeObjects = new List<GameObject>();
        }
        // Einmalige Unity-/Reflection-Referenzen pro nachgeruestetem Cockpitbutton.
        private sealed class FCMatrixInteractionCache
        {
            public Behaviour? ButtonBehaviour;
            public Collider[] Colliders = Array.Empty<Collider>();
            public Behaviour? InteractionBehaviour;
            public Component? Interaction;
            public PropertyInfo? IsInteractive;
            public MethodInfo? SetInteractive;
        }

        // MATRIX-EINSTELLUNGEN (Standard: erster Clip, Index 0).
        // Bevorzugt den Clipnamen, falls gesetzt; andernfalls wird der Index verwendet.
        private const string FCMatrixAnimationName = "";
        private const int FCMatrixAnimationIndex = 0;
        private static readonly Dictionary<Component, Component> fcMatrixButtons = new Dictionary<Component, Component>();
        private static readonly Dictionary<Component, FCRealPoliceFlash> fcMatrixButtonEntries = new Dictionary<Component, FCRealPoliceFlash>();
        private static Harmony? fcMatrixHarmony;
        private static readonly Dictionary<Component, string> fcCockpitButtonKinds = new Dictionary<Component, string>();

        // Direkte Unity-Legacy-Animation: der RTW besitzt die Clips auf der
        // Animation-Komponente, aber die exportierte matrixAnimations-Liste ist leer.
        // Die Spielmethode UpdateRemote wird deshalb fuer POL_FC NICHT aufgerufen.
        private static bool FCPlayPoliceMatrix(FCRealPoliceFlash entry, bool enabled)
        {
            if (entry.MatrixRoot == null || entry.MatrixController == null) return false;
            Animation animation = entry.MatrixController.GetComponent<Animation>();
            if (animation == null)
            {
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Unity Animation am Quad fehlt.");
                return false;
            }
            string clipName = enabled ? "RTW_matrix_Einsatz" : "RTW_matrix_empty";
            AnimationClip clip = animation.GetClip(clipName);
            if (clip == null)
            {
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Clip nicht gefunden: " + clipName);
                return false;
            }
            animation.enabled = true;
            animation.Stop();
            // Nur den Zustand dieser Fahrzeuginstanz konfigurieren, nicht den
            // gemeinsam verwendeten AnimationClip anderer Fahrzeuge veraendern.
            AnimationState state = animation[clipName];
            if (state != null) state.wrapMode = WrapMode.Loop;
            if (!animation.Play(clipName))
            {
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Animation.Play fehlgeschlagen: " + clipName);
                return false;
            }
            FieldInfo maskField = FCNativeField(entry.MatrixController.GetType(), "functionMask");
            if (maskField != null)
            {
                int mask = enabled ? 1 : 0;
                maskField.SetValue(entry.MatrixController, mask);
            }
            // Keine native Changed-Event-Kaskade bei dieser nachgerüsteten Matrix.
            // Das POL_FC-Panel ist absichtlich aus CarPanelController.panels entfernt,
            // weil sein nativer GenericUpdate zuvor eine NullReferenceException auslöste.
            // Für diese Direktsteuerung genügen Clip, functionMask und Button-Sprite.
            entry.MatrixLastEnabled = enabled;
            // FAST PATH: Beim normalen Matrix-Tastendruck KEIN CarPanel.UpdateState().
            // Dieser native Aufruf kann sämtliche CarFunctionElements erneut auswerten
            // und verursacht bei nachgerüsteten Panels einen spürbaren Frame-Hänger.
            // Die Matrix ist bereits oben animiert und der native functionMask gesetzt;
            // jetzt nur die registrierten FireControl-Buttons visuell synchronisieren.
            FCUpdateMatrixButtonSprites(entry);
            // Die separate Blaulicht-/Interaktionsreparatur in FCUpdatePoliceMatrix
            // bleibt unangetastet und wird bei Maskenänderungen weiter aktiv.
            UnityEngine.Debug.Log("[FireControl MATRIX] Direktanimation " + clipName + " | " + (enabled ? "EIN" : "AUS"));
            return true;
        }

        // Der exportierte MatrixButton hat ohne native matrixAnimations-Liste
        // animationIndex=-1. Daher meldet IsActive() immer false, obwohl die
        // Matrix ueber functionMask korrekt eingeschaltet wurde. Nur das eigene
        // POL_FC-Matrixpanel bekommt den passenden visuellen Zustand.
        // Der originale PanelElement.UpdateState kann den Sprite nach unserem
        // Tastendruck wieder ueberschreiben. Der Postfix korrigiert ausschliesslich
        // die registrierten POL_FC-Matrixbuttons nach nativen Panel-Updates.
        private static void FCMatrixStatePostfix(object __instance)
        {
            Component button = __instance as Component;
            if (button == null || !fcMatrixButtonEntries.TryGetValue(button, out FCRealPoliceFlash entry)) return;
            // Kein kompletter Panel-/Audio-/Masken-Scan nach jedem nativen Update.
            // Der Zustand wurde zuletzt synchronisiert und der periodische
            // FireControl-Check liest die tatsächlichen Shortcuts weiterhin aus.
            if (fcCockpitButtonKinds.TryGetValue(button, out string? kind))
            {
                bool active = kind == "Blaulicht" ? entry.BlueLastKnown :
                    kind == "Martinhorn" ? entry.HornVisualLastKnown : entry.RearWarningEnabled;
                FCSetCockpitSprite(entry, kind, active);
                return;
            }
            FCApplyMatrixButtonSprite(button, entry);
            // Die Interaktion NICHT synchron im nativen Panel-Update reparieren.
            // Gerade beim Blaulichtwechsel ruft das Spiel PanelElement.UpdateState
            // mehrfach auf. Die Reparatur erfolgt entkoppelt im periodischen Check.
        }

        // Die originale PanelElement-Klasse besitzt zwei verschiedene Anzeigeziele:
        // target (SpriteRenderer) und targetImage (UnityEngine.UI.Image).
        // UnityEngine.UI ist in diesem Projekt nicht referenziert, daher wird
        // targetImage ausschliesslich ueber Reflection angesprochen.
        private static readonly HashSet<int> fcMatrixSpriteWarnings = new HashSet<int>();
        // Asset-Suche höchstens einmal pro Matrix-Sprite; nie pro Tastendruck.
        private static readonly Dictionary<string, Sprite> fcMatrixSpriteCache = new Dictionary<string, Sprite>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> fcMatrixSpriteScanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static void FCApplyMatrixButtonSprite(Component button, FCRealPoliceFlash entry)
        {
            try
            {
                bool active = entry.MatrixLastEnabled ?? false;
                // Bei nativen Panel-Callbacks direkt den vorbereiteten Renderer setzen.
                // Kein Reflection-Lookup und keine Sprite-Ressourcensuche pro Blaulichtwechsel.
                if (entry.MatrixButtonRenderer != null)
                {
                    Sprite? cachedSprite = active ? entry.MatrixSpriteOn : entry.MatrixSpriteOff;
                    if (cachedSprite != null)
                    {
                        if (entry.MatrixButtonRenderer.sprite != cachedSprite)
                            entry.MatrixButtonRenderer.sprite = cachedSprite;
                        return;
                    }
                }
                FCNativeField(button.GetType(), "animationIndex")?.SetValue(button, 0);
                string spriteField = active ? "activeState" : "onState";
                string wantedSprite = active ? "kef_matrix_a" : "kef_matrix";
                FieldInfo spriteReference = FCNativeField(button.GetType(), spriteField);
                Sprite sprite = spriteReference?.GetValue(button) as Sprite;

                // Die exportierte onState-Referenz ist nicht zwingend das
                // Standbild kef_matrix. Beide Zustaende explizit nach Namen
                // aufloesen und am geklonten RTW-Button zwischenspeichern.
                if (sprite == null || !string.Equals(sprite.name, wantedSprite, StringComparison.OrdinalIgnoreCase))
                {
                    Sprite matching = null;
                    if (!fcMatrixSpriteScanned.Contains(wantedSprite))
                    {
                        fcMatrixSpriteScanned.Add(wantedSprite);
                        foreach (Sprite candidate in Resources.FindObjectsOfTypeAll<Sprite>())
                            if (candidate != null && string.Equals(candidate.name, wantedSprite, StringComparison.OrdinalIgnoreCase))
                            { matching = candidate; fcMatrixSpriteCache[wantedSprite] = candidate; break; }
                    }
                    else fcMatrixSpriteCache.TryGetValue(wantedSprite, out matching);
                    if (matching != null)
                    {
                        sprite = matching;
                        spriteReference?.SetValue(button, matching);
                    }
                    else if (fcMatrixSpriteWarnings.Add(button.GetInstanceID() * 2 + (active ? 1 : 0)))
                        UnityEngine.Debug.LogWarning("[FireControl MATRIX] Stand-/Aktiv-Sprite nicht gefunden: " + wantedSprite +
                            " | Button=" + button.name + " | Fallback=" + (sprite == null ? "FEHLT" : sprite.name));
                }

                SpriteRenderer renderer = FCNativeField(button.GetType(), "target")?.GetValue(button) as SpriteRenderer;
                if (renderer == null) renderer = button.GetComponent<SpriteRenderer>();
                if (renderer == null) renderer = button.GetComponentInChildren<SpriteRenderer>(true);
                if (renderer != null)
                {
                    entry.MatrixButtonRenderer = renderer;
                    if (active) entry.MatrixSpriteOn = sprite;
                    else entry.MatrixSpriteOff = sprite;
                    // Fehlendes Gegenstueck vorab aus dem einmalig aufgebauten Cache lesen.
                    if (entry.MatrixSpriteOff == null) fcMatrixSpriteCache.TryGetValue("kef_matrix", out entry.MatrixSpriteOff);
                    if (entry.MatrixSpriteOn == null) fcMatrixSpriteCache.TryGetValue("kef_matrix_a", out entry.MatrixSpriteOn);
                }

                // PanelElement.targetImage ist ein UnityEngine.UI.Image, das wir
                // ohne zusaetzlichen Assemblyverweis ueber die Sprite-Property setzen.
                object targetImage = FCNativeField(button.GetType(), "targetImage")?.GetValue(button);
                bool imageChanged = false;
                if (targetImage is UnityEngine.Object unityImage && unityImage != null && sprite != null)
                {
                    PropertyInfo imageSprite = targetImage.GetType().GetProperty("sprite", BindingFlags.Public | BindingFlags.Instance);
                    if (imageSprite != null && imageSprite.CanWrite)
                    {
                        imageSprite.SetValue(targetImage, sprite, null);
                        imageChanged = true;
                    }
                }
                if (renderer != null && sprite != null)
                {
                    renderer.sprite = sprite;
                    renderer.enabled = true;
                }

                FieldInfo stateField = FCNativeField(button.GetType(), "elementState");
                if (stateField != null) stateField.SetValue(button, Enum.ToObject(stateField.FieldType, active ? 2 : 1));

                if ((sprite == null || (renderer == null && !imageChanged)) && fcMatrixSpriteWarnings.Add(button.GetInstanceID()))
                    UnityEngine.Debug.LogWarning("[FireControl MATRIX] Button-Diagnose " + button.name +
                        " | Status=" + (active ? "EIN" : "AUS") +
                        " | Sprite=" + (sprite == null ? "FEHLT" : sprite.name) +
                        " | target=" + (renderer == null ? "FEHLT" : renderer.name) +
                        " | targetImage=" + (targetImage == null ? "FEHLT" : targetImage.GetType().FullName));
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Button-Sprite-Update: " + ex.Message);
            }
        }

        // Three independent cockpit controls. Their sprites are cached at setup.
        // The original RTW_Matrix click fast path remains entirely unchanged.
        private static Sprite? FCCockpitSprite(string name)
        {
            if (!fcMatrixSpriteScanned.Contains(name))
            {
                fcMatrixSpriteScanned.Add(name);
                foreach (Sprite candidate in Resources.FindObjectsOfTypeAll<Sprite>())
                    if (candidate != null && string.Equals(candidate.name, name, StringComparison.OrdinalIgnoreCase))
                    { fcMatrixSpriteCache[name] = candidate; break; }
            }
            fcMatrixSpriteCache.TryGetValue(name, out Sprite? result);
            return result;
        }

        private static int FCReadCarLightMask(FCRealPoliceFlash entry)
        {
            object? raw = entry.MatrixBlueMaskProperty != null
                ? entry.MatrixBlueMaskProperty.GetValue(entry.Controller, null)
                : entry.MatrixBlueMaskField?.GetValue(entry.Controller);
            if (raw == null)
            {
                entry.MatrixBlueMaskProperty = AccessTools.Property(entry.Controller.GetType(), "Mask");
                entry.MatrixBlueMaskField = FCNativeField(entry.Controller.GetType(), "Mask");
                raw = entry.MatrixBlueMaskProperty != null
                    ? entry.MatrixBlueMaskProperty.GetValue(entry.Controller, null)
                    : entry.MatrixBlueMaskField?.GetValue(entry.Controller);
            }
            return raw == null ? 0 : Convert.ToInt32(raw);
        }

        private static bool FCBlueEnabled(FCRealPoliceFlash entry) =>
            (FCReadCarLightMask(entry) & entry.BlueMask) != 0;

        private static bool FCSetBlueEnabled(FCRealPoliceFlash entry, bool enabled)
        {
            int oldMask = FCReadCarLightMask(entry);
            int newMask = enabled ? oldMask | entry.BlueMask : oldMask & ~entry.BlueMask;
            if (newMask == oldMask) return true;
            // Use the same native light mask that the game's shortcut controls.
            // Never overwrite other bits (turn indicators, headlights etc.).
            PropertyInfo? property = entry.MatrixBlueMaskProperty ?? AccessTools.Property(entry.Controller.GetType(), "Mask");
            if (property != null && property.CanWrite)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try { property.SetValue(entry.Controller, newMask, null); }
                finally {
                    watch.Stop();
                    if (watch.ElapsedMilliseconds >= 8)
                        UnityEngine.Debug.LogWarning("[FC PERFORMANCE] Blaulicht Mask-Setter: " +
                            watch.ElapsedMilliseconds + " ms (" + (enabled ? "EIN" : "AUS") + ")");
                }
                return true;
            }
            FieldInfo? field = entry.MatrixBlueMaskField ?? FCNativeField(entry.Controller.GetType(), "Mask");
            if (field != null && !field.IsInitOnly)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try { field.SetValue(entry.Controller, newMask); }
                finally {
                    watch.Stop();
                    if (watch.ElapsedMilliseconds >= 8)
                        UnityEngine.Debug.LogWarning("[FC PERFORMANCE] Blaulicht Mask-Feld: " +
                            watch.ElapsedMilliseconds + " ms (" + (enabled ? "EIN" : "AUS") + ")");
                }
                return true;
            }
            UnityEngine.Debug.LogWarning("[FC COCKPIT] CarLightController.Mask ist nicht schreibbar.");
            return false;
        }

        private static bool FCHornActive(FCRealPoliceFlash entry)
        {
            Transform? horn = entry.Root.Find("VehicleSoundsPKW/Controllable/Martinhorn");
            // AudioSource per Reflection: avoids an extra UnityEngine.AudioModule
            // compile reference; the component is supplied by the running game.
            Component? source = horn == null ? null : horn.GetComponent("AudioSource");
            if (source == null) return entry.HornLastKnown;
            PropertyInfo? playing = AccessTools.Property(source.GetType(), "isPlaying");
            if (playing == null) return entry.HornLastKnown;
            try { return Convert.ToBoolean(playing.GetValue(source, null)); }
            catch { return entry.HornLastKnown; }
        }

        private static bool FCToggleHorn(FCRealPoliceFlash entry)
        {
            Type? controllerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarSoundController");
            Component? controller = controllerType == null ? null : entry.Root.GetComponentInChildren(controllerType, true);
            if (controller == null) return false;
            // Prefer the game's own controllable sound API. No AudioSource.Play()
            // because the original vehicle chooses the horn clip itself.
            bool desired = !FCHornActive(entry);
            foreach (string methodName in new[] { "SetSound", "SetSoundState", "SetActive" })
            {
                MethodInfo? method = AccessTools.Method(controller.GetType(), methodName, new[] { typeof(string), typeof(bool) });
                if (method == null) continue;
                method.Invoke(controller, new object[] { "Martinhorn", desired });
                entry.HornLastKnown = desired;
                return true;
            }
            foreach (string methodName in new[] { "ToggleSound", "Toggle" })
            {
                MethodInfo? method = AccessTools.Method(controller.GetType(), methodName, new[] { typeof(string) });
                if (method == null) continue;
                method.Invoke(controller, new object[] { "Martinhorn" });
                entry.HornLastKnown = desired;
                return true;
            }
            // In some game versions sounds use the same index/mask design as lights.
            MethodInfo? getIndex = AccessTools.Method(controller.GetType(), "GetSoundIndex", new[] { typeof(string) });
            PropertyInfo? maskProperty = AccessTools.Property(controller.GetType(), "Mask");
            FieldInfo? maskField = FCNativeField(controller.GetType(), "Mask");
            if (getIndex != null && (maskProperty != null || maskField != null))
            {
                object? rawIndex = getIndex.Invoke(controller, new object[] { "Martinhorn" });
                if (rawIndex is int index && index >= 0 && index < 31)
                {
                    object? rawMask = maskProperty != null ? maskProperty.GetValue(controller, null) : maskField?.GetValue(controller);
                    int oldMask = rawMask == null ? 0 : Convert.ToInt32(rawMask);
                    int mask = desired ? oldMask | (1 << index) : oldMask & ~(1 << index);
                    if (maskProperty != null && maskProperty.CanWrite)
                    { maskProperty.SetValue(controller, mask, null); entry.HornLastKnown = desired; return true; }
                    if (maskField != null && !maskField.IsInitOnly)
                    { maskField.SetValue(controller, mask); entry.HornLastKnown = desired; return true; }
                }
            }
            UnityEngine.Debug.LogWarning("[FC COCKPIT] Native Martinhorn-API unbekannt; bitte CarSoundController-Diagnose bereitstellen. Keine fremden Audio-Clips erzwungen.");
            return false;
        }

        private static void FCSetRearWarning(FCRealPoliceFlash entry, bool enabled)
        {
            entry.RearWarningEnabled = enabled;
            foreach (Behaviour curve in entry.RearWarningCurves)
                if (curve != null) curve.enabled = enabled;
        }

        private static void FCSetCockpitSprite(FCRealPoliceFlash entry, string kind, bool active)
        {
            if (!entry.CockpitSprites.TryGetValue(kind, out SpriteRenderer? renderer) || renderer == null) return;
            if (!entry.CockpitSpritePairs.TryGetValue(kind, out Sprite[]? states)) return;
            Sprite target = states[active ? 1 : 0];
            if (target != null && renderer.sprite != target) renderer.sprite = target;
        }

        private static void FCSyncCockpitSprites(FCRealPoliceFlash entry, bool force = false)
        {
            if (entry.MatrixPanel == null) return;
            // Nur beim periodischen Abgleich die nativen Zustände abfragen.
            // Im Klickpfad werden die gecachten Zustände direkt gesetzt.
            entry.BlueLastKnown = FCBlueEnabled(entry);
            entry.HornVisualLastKnown = FCHornActive(entry);
            FCSetCockpitSprite(entry, "Blaulicht", entry.BlueLastKnown);
            FCSetCockpitSprite(entry, "Martinhorn", entry.HornVisualLastKnown);
            FCSetCockpitSprite(entry, "Heckabsicherung", entry.RearWarningEnabled);
        }

        private void FCRegisterCockpitButtons(FCRealPoliceFlash entry)
        {
            if (entry.MatrixPanel == null) return;
            Type? buttonType = AccessTools.TypeByName("LocalPanel.MatrixButton");
            Type? interactionType = AccessTools.TypeByName("LocalInteraction");
            if (buttonType == null || interactionType == null) return;

            // Das vorhandene RTW_Matrix-Objekt besitzt eine vom Spiel wirklich
            // registrierte LocalInteraction mit korrekter Collider-/Button-Hierarchie.
            // AddComponent<LocalInteraction>() an einem schon gestarteten Panel
            // reicht dagegen in dieser Spielversion nicht fuer die Interaktion.
            // Deshalb die FUNKTIONIERENDE Matrix-Taste klonen statt die drei
            // Sprite-Dummys nachtraeglich mit Einzelkomponenten zu bestuecken.
            Transform? template = entry.MatrixPanel.Find("RTW_Matrix");
            if (template == null || template.GetComponent(buttonType) == null ||
                template.GetComponent(interactionType) == null)
            {
                UnityEngine.Debug.LogWarning("[FC COCKPIT] RTW_Matrix als Klickvorlage nicht gefunden.");
                return;
            }
            foreach (string name in new[] { "Blaulicht", "Martinhorn", "Heckabsicherung" })
            {
                Transform? placeholder = entry.MatrixPanel.Find(name);
                if (placeholder == null) continue;

                // Wiederholte Registrierung nicht erneut klonen.
                if (entry.CockpitButtons.ContainsKey(name)) continue;

                Vector3 position = placeholder.localPosition;
                Quaternion rotation = placeholder.localRotation;
                Vector3 scale = placeholder.localScale;
                // Das bereits am Dummy eingestellte AUS-Sprite direkt uebernehmen.
                // Dadurch ist der Grundzustand auch ohne globale Asset-Suche sicher.
                SpriteRenderer? originalSprite = placeholder.Find("sprite")?.GetComponent<SpriteRenderer>();
                if (originalSprite != null && originalSprite.sprite != null)
                {
                    string spriteKey = name.ToLowerInvariant();
                    fcMatrixSpriteCache[spriteKey] = originalSprite.sprite;
                    fcMatrixSpriteScanned.Add(spriteKey);
                }

                // Der Dummy darf keinesfalls einen Klick auf die neue Taste verdecken.
                // Bei Destroy() bleibt er bis Frame-Ende erhalten; sofort deaktivieren.
                placeholder.gameObject.SetActive(false);
                placeholder.name = "FC_OLD_" + name;

                GameObject clone = UnityEngine.Object.Instantiate(template.gameObject,
                    entry.MatrixPanel, false);
                clone.name = name;
                clone.transform.localPosition = position;
                clone.transform.localRotation = rotation;
                clone.transform.localScale = scale;
                clone.SetActive(true);

                Component? button = clone.GetComponent(buttonType);
                Component? interaction = clone.GetComponent(interactionType);
                SpriteRenderer? sprite = clone.transform.Find("sprite")?.GetComponent<SpriteRenderer>();
                if (button == null || interaction == null || sprite == null)
                {
                    UnityEngine.Debug.LogWarning("[FC COCKPIT] Klickvorlage fehlerhaft: " + name);
                    UnityEngine.Object.Destroy(clone);
                    placeholder.gameObject.SetActive(true);
                    placeholder.name = name;
                    continue;
                }

                // Geklont werden ebenfalls die vollstaendig eingerichteten
                // LocalInteraction-/BoxCollider-/MatrixButton-Komponenten.
                // Nur die visuellen Zustaende werden ausgetauscht. Die eigene
                // Harmony-Prefix steuert den Klick und blockiert die native
                // Matrixfunktion fuer diese drei separat registrierten Tasten.
                FCNativeField(button.GetType(), "target")?.SetValue(button, sprite);
                FCNativeField(button.GetType(), "onState")?.SetValue(button,
                    FCCockpitSprite(name.ToLowerInvariant()));
                FCNativeField(button.GetType(), "activeState")?.SetValue(button,
                    FCCockpitSprite(name.ToLowerInvariant() + "_a"));
                FCNativeField(button.GetType(), "animationIndex")?.SetValue(button, 0);

                fcMatrixButtonEntries[button] = entry;
                fcCockpitButtonKinds[button] = name;
                entry.CockpitButtons[name] = button;
                entry.CockpitSprites[name] = sprite;
                entry.CockpitSpritePairs[name] = new Sprite[] {
                    FCCockpitSprite(name.ToLowerInvariant())!,
                    FCCockpitSprite(name.ToLowerInvariant() + "_a")!
                };
                if (!entry.MatrixRegisteredButtons.Contains(button))
                    entry.MatrixRegisteredButtons.Add(button);
                // Nur unsere zusaetzlichen Kopien und niemals die originale
                // RTW_Matrix-Taste in entry.Addons verwalten.
                entry.Addons.Add(clone);
                FCEnsureMatrixButtonInteraction(button);
                UnityEngine.Object.Destroy(placeholder.gameObject);
                UnityEngine.Debug.Log("[FC COCKPIT] Klickbare Taste aus RTW_Matrix geklont: " + name);
            }
            FCSyncCockpitSprites(entry, true);
        }

        // Haelt ausschliesslich die registrierte POL_FC-Matrixtaste benutzbar.
        // Keine Veraenderungen an Blaulicht, anderen Cockpitknopfen oder Fahrzeugen.
        private static void FCEnsureMatrixButtonInteraction(Component button)
        {
            if (button == null || !fcMatrixButtonEntries.TryGetValue(button, out FCRealPoliceFlash entry)) return;
            if (!entry.MatrixInteractionCache.TryGetValue(button, out FCMatrixInteractionCache? cached))
            {
                cached = new FCMatrixInteractionCache();
                cached.ButtonBehaviour = button as Behaviour;
                cached.Colliders = button.GetComponents<Collider>();
                Type? interactionType = AccessTools.TypeByName("LocalInteraction");
                cached.Interaction = interactionType == null ? null : button.GetComponent(interactionType);
                cached.InteractionBehaviour = cached.Interaction as Behaviour;
                if (cached.Interaction != null)
                {
                    Type type = cached.Interaction.GetType();
                    cached.IsInteractive = AccessTools.Property(type, "IsInteractive");
                    cached.SetInteractive = AccessTools.Method(type, "SetInteractive", new[] { typeof(bool) });
                }
                entry.MatrixInteractionCache[button] = cached;
            }
            // Fast path: kein GetComponents, TypeByName oder Method-Lookup pro Kontrolle.
            if (!button.gameObject.activeSelf) button.gameObject.SetActive(true);
            if (cached.ButtonBehaviour != null && !cached.ButtonBehaviour.enabled) cached.ButtonBehaviour.enabled = true;
            foreach (Collider collider in cached.Colliders)
                if (collider != null && !collider.enabled) collider.enabled = true;
            if (cached.InteractionBehaviour != null && !cached.InteractionBehaviour.enabled)
                cached.InteractionBehaviour.enabled = true;
            if (cached.Interaction == null || cached.SetInteractive == null) return;
            try
            {
                if (cached.IsInteractive != null &&
                    Convert.ToBoolean(cached.IsInteractive.GetValue(cached.Interaction, null))) return;
                cached.SetInteractive.Invoke(cached.Interaction, new object[] { true });
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Button-Interaktion: " + ex.Message);
            }
        }

        private static void FCUpdateMatrixButtonSprites(FCRealPoliceFlash entry)
        {
            // Die Matrixbuttons werden einmal beim Panel-Aufbau registriert.
            // Kein TypeByName/GetComponentsInChildren bei jedem Tastendruck.
            foreach (Component button in entry.MatrixRegisteredButtons)
                if (button != null && fcMatrixButtonEntries.ContainsKey(button))
                {
                    if (fcCockpitButtonKinds.TryGetValue(button, out string? kind))
                        FCSetCockpitSprite(entry, kind, kind == "Blaulicht" ? entry.BlueLastKnown :
                            kind == "Martinhorn" ? entry.HornVisualLastKnown : entry.RearWarningEnabled);
                    else FCApplyMatrixButtonSprite(button, entry);
                }
        }

        private static bool FCMatrixButtonPrefix(object __instance)
        {
            Component button = __instance as Component;
            if (button == null || !fcMatrixButtonEntries.TryGetValue(button, out FCRealPoliceFlash entry))
                return true;
            try
            {
                if (fcCockpitButtonKinds.TryGetValue(button, out string? kind))
                {
                    if (kind == "Blaulicht")
                    {
                        bool target = !FCBlueEnabled(entry);
                        if (FCSetBlueEnabled(entry, target))
                        {
                            entry.BlueLastKnown = target;
                            entry.MatrixLastBlueMask = FCReadCarLightMask(entry);
                            FCSetCockpitSprite(entry, kind, target);
                        }
                    }
                    else if (kind == "Martinhorn")
                    {
                        bool previous = FCHornActive(entry);
                        if (FCToggleHorn(entry))
                        {
                            entry.HornVisualLastKnown = !previous;
                            FCSetCockpitSprite(entry, kind, entry.HornVisualLastKnown);
                        }
                    }
                    else if (kind == "Heckabsicherung")
                    {
                        FCSetRearWarning(entry, !entry.RearWarningEnabled);
                        FCSetCockpitSprite(entry, kind, entry.RearWarningEnabled);
                    }
                    // Shortcut-Abgleich später, nicht noch ein natives Panel-Update im Klick.
                    entry.NextCockpitSync = Time.unscaledTime + 0.20f;
                }
                else
                {
                    bool next = !(entry.MatrixLastEnabled ?? false);
                    FCPlayPoliceMatrix(entry, next);
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Direktsteuerung fehlgeschlagen: " + ex);
            }
            // Nur die von FireControl registrierte POL_FC-Taste abfangen.
            return false;
        }

        private static void FCEnsureMatrixClips(FCRealPoliceFlash entry, Transform sourceMatrix)
        {
            if (entry.MatrixController == null) return;
            Animation target = entry.MatrixController.GetComponent<Animation>();
            Animation source = sourceMatrix == null ? null : sourceMatrix.GetComponentInChildren<Animation>(true);
            if (target == null) return;
            foreach (string name in new[] { "RTW_matrix_empty", "RTW_matrix_Einsatz" })
            {
                if (target.GetClip(name) != null) continue;
                AnimationClip clip = source == null ? null : source.GetClip(name);
                if (clip == null)
                {
                    UnityEngine.Debug.LogWarning("[FireControl MATRIX] Clip fehlt auch im POL_FC-Prefab: " + name);
                    continue;
                }
                target.AddClip(clip, name);
            }
            UnityEngine.Debug.Log("[FireControl MATRIX] Legacy-Clips: empty=" + (target.GetClip("RTW_matrix_empty") != null) +
                " | Einsatz=" + (target.GetClip("RTW_matrix_Einsatz") != null));
        }

        private static void FCInstallMatrixButtonPatch()
        {
            if (fcMatrixHarmony != null) return;
            Type type = AccessTools.TypeByName("LocalPanel.MatrixButton");
            MethodInfo method = type == null ? null : AccessTools.Method(type, "OnBeginUse");
            if (method == null) return;
            var harmony = new Harmony("de.notruf112.firecontrol.matrixbutton");
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(ModMenu), nameof(FCMatrixButtonPrefix)));
            // MatrixButton erbt UpdateState von PanelElement. Nur nach dessen
            // Ausfuehrung wird der POL_FC-Button optisch synchronisiert.
            Type elementType = AccessTools.TypeByName("LocalPanel.PanelElement");
            MethodInfo stateMethod = elementType == null ? null : AccessTools.Method(elementType, "UpdateState");
            if (stateMethod != null)
                harmony.Patch(stateMethod, postfix: new HarmonyMethod(typeof(ModMenu), nameof(FCMatrixStatePostfix)));
            fcMatrixHarmony = harmony;
        }

        private void FCSetupPoliceMatrix(FCRealPoliceFlash entry)
        {
            if (entry.MatrixRoot == null) return;
            Type matrixType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarMatrixController");
            Type panelType = AccessTools.TypeByName("LocalPanel.CarPanel");
            Type buttonType = AccessTools.TypeByName("LocalPanel.MatrixButton");
            Type panelControllerType = AccessTools.TypeByName("LocalPanel.CarPanelController");
            if (matrixType == null || panelType == null || buttonType == null || panelControllerType == null) return;
            Component matrix = entry.MatrixRoot.GetComponentInChildren(matrixType, true);
            if (matrix == null) return;
            entry.MatrixController = matrix;
            // Die exportierte native matrixAnimations-Liste ist leer. BuildMatrixSetup()
            // wuerde die zwei bereits vorhandenen Unity-Animation-Clips entfernen.
            // Stattdessen Clips erhalten bzw. vom POL_FC-Prefab nachtragen.
            FCEnsureMatrixClips(entry, fcVehiclePrefab == null ? null : fcVehiclePrefab.transform.Find("Matrix"));
            Transform? sourcePanel = fcVehiclePrefab == null ? null : fcVehiclePrefab.transform.Find("VehicleCockpitPanel_RTW_Matrix");
            Transform panel = entry.Root.Find("VehicleCockpitPanel_RTW_Matrix");
            if (panel == null && sourcePanel != null)
            {
                GameObject clone = UnityEngine.Object.Instantiate(sourcePanel.gameObject, entry.Root, false);
                clone.name = sourcePanel.name;
                clone.SetActive(true);
                entry.Addons.Add(clone);
                panel = clone.transform;
            }
            if (panel == null) return;
            entry.MatrixPanel = panel;
            panel.gameObject.SetActive(true);
            Component mainController = entry.Root.GetComponent(panelControllerType);
            Component carPanel = panel.GetComponent(panelType);
            if (mainController == null || carPanel == null) return;
            // Das originale Setup() sucht die Matrix nicht selbst: explizit verknuepfen.
            FCNativeField(panelControllerType, "matrixController")?.SetValue(mainController, matrix);
            // WICHTIG: Das nachgeruestete RTW-Matrixpanel darf NICHT in
            // CarPanelController.panels stehen. Dessen natives GenericUpdate()
            // ruft sonst CarFunctionElement.GenericUpdate() auf geklonten
            // Elemente-Referenzen auf (NullReferenceException bei Spielstart).
            // Unser MatrixButton wird separat per Harmony/FCRefreshMatrixPanel
            // gesteuert; die Originalpanels muessen unveraendert bleiben.
            FieldInfo panelsField = FCNativeField(panelControllerType, "panels");
            Array originalPanels = panelsField?.GetValue(mainController) as Array;
            if (originalPanels != null)
            {
                bool containsAddon = false;
                foreach (object item in originalPanels)
                    if (ReferenceEquals(item, carPanel)) { containsAddon = true; break; }
                if (containsAddon)
                {
                    Array cleanPanels = Array.CreateInstance(panelType, originalPanels.Length - 1);
                    int write = 0;
                    foreach (object item in originalPanels)
                        if (!ReferenceEquals(item, carPanel)) cleanPanels.SetValue(item, write++);
                    panelsField?.SetValue(mainController, cleanPanels);
                }
            }
            AccessTools.Method(panelType, "Setup")?.Invoke(carPanel, new object[] { mainController });
            // Bei Laufzeit-Anbau wurde Start() bereits ausgefuehrt: Panel selbst initialisieren.
            Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
            Type soundType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarSoundController");
            Component car = carType == null ? null : entry.Root.GetComponent(carType);
            Component sound = soundType == null ? null : entry.Root.GetComponentInChildren(soundType, true);
            AccessTools.Method(panelType, "Initialize")?.Invoke(carPanel, new object?[] { car, sound, entry.Controller, matrix });
            Component[] buttons = panel.GetComponentsInChildren(buttonType, true);
            FCInstallMatrixButtonPatch();
            foreach (Component button in buttons)
            {
                fcMatrixButtons[button] = matrix;
                fcMatrixButtonEntries[button] = entry;
                if (!entry.MatrixRegisteredButtons.Contains(button)) entry.MatrixRegisteredButtons.Add(button);
                FCNativeField(button.GetType(), "animationIndex")?.SetValue(button, 0);
            }
            if (buttons.Length > 0) FCRegisterCockpitButtons(entry);
            // Nachtraeglich eingefuegte Panels erhalten keinen regulaeren Start()-Durchlauf
            // des bereits laufenden CarPanelController. Den Matrixknopf deshalb sofort
            // in den bedienbaren Zustand versetzen und seine Interaktion freigeben.
            FCPlayPoliceMatrix(entry, false);
            // Das Panel wird in ein bereits gestartetes Fahrzeug eingesetzt.
            // Native Start-/Panel-Updates koennen die Interaktion im selben Frame
            // erneut sperren. Einmalig zeitversetzt nachinitialisieren.
            StartCoroutine(FCFinalizeMatrixPanel(entry));
        }

        private IEnumerator FCFinalizeMatrixPanel(FCRealPoliceFlash entry)
        {
            // Kein Update-Loop und keine globale Suche: nur dieses neue Panel.
            yield return null;
            yield return new WaitForEndOfFrame();
            if (entry.MatrixPanel == null || entry.MatrixController == null) yield break;
            FCRefreshMatrixPanel(entry);
            yield return new WaitForSecondsRealtime(0.5f);
            if (entry.MatrixPanel == null || entry.MatrixController == null) yield break;
            FCRefreshMatrixPanel(entry);
            Type buttonType = AccessTools.TypeByName("LocalPanel.MatrixButton");
            if (buttonType == null) yield break;
            foreach (Component button in entry.MatrixPanel.GetComponentsInChildren(buttonType, true))
            {
                if (button == null) continue;
                Component interaction = button.GetComponent(AccessTools.TypeByName("LocalInteraction") ?? typeof(Transform));
                UnityEngine.Debug.Log("[FireControl MATRIX] Nachinitialisierung: Button=" + button.name +
                    " | aktiv=" + button.gameObject.activeInHierarchy +
                    " | Collider=" + (button.GetComponent<Collider>() != null) +
                    " | LocalInteraction=" + (interaction != null && !(interaction is Transform)) +
                    " | Patch=" + (fcMatrixHarmony != null));
            }
        }

        // Nur das zusaetzliche Matrixpanel aktualisieren. Die anderen Cockpitpanels
        // und ihre originalen Schaltbedingungen werden nicht veraendert.
        private static void FCRefreshMatrixPanel(FCRealPoliceFlash entry)
        {
            if (entry.MatrixPanel == null || entry.MatrixController == null) return;
            Type panelType = AccessTools.TypeByName("LocalPanel.CarPanel");
            Type buttonType = AccessTools.TypeByName("LocalPanel.MatrixButton");
            if (panelType == null || buttonType == null) return;
            Component panel = entry.MatrixPanel.GetComponent(panelType);
            if (panel == null) return;
            try
            {
                // Das Matrixpanel soll unabhaengig vom Motorstatus benutzbar sein.
                // Bei den originalen Panels bleibt die Motorabhaengigkeit bestehen.
                PropertyInfo maskProperty = AccessTools.Property(entry.MatrixController.GetType(), "Mask");
                FieldInfo maskField = FCNativeField(entry.MatrixController.GetType(), "Mask");
                object raw = maskProperty != null ? maskProperty.GetValue(entry.MatrixController, null)
                    : maskField?.GetValue(entry.MatrixController);
                int matrixMask = raw == null ? 0 : Convert.ToInt32(raw);
                // No native CarPanel.UpdateState here: the cloned panel has no
                // complete native function-element wiring. Calling it caused
                // crashes/hitches in earlier builds. Only FireControl elements
                // are updated, exactly as in the working matrix fast path.
                FCUpdateMatrixButtonSprites(entry);
                foreach (Component button in entry.MatrixPanel.GetComponentsInChildren(buttonType, true))
                {
                    if (button == null || !fcMatrixButtonEntries.ContainsKey(button)) continue;
                    FCEnsureMatrixButtonInteraction(button);
                }
            }
            catch (Exception ex)
            {
                // Fehler nur im Unity/BepInEx-Log ausgeben; keine anderen Panels beeinflussen.
                UnityEngine.Debug.LogWarning("[FireControl] Matrixpanel-Interaktion: " + ex.Message);
            }
        }

        private readonly List<FCRealPoliceFlash> fcRealPolice = new List<FCRealPoliceFlash>();
        private bool fcRealPoliceEnabled = true;

        // Spawn-Registrierung: kein globaler 6-Sekunden-Scan im laufenden Spiel.
        // Der Harmony-Hook merkt sich nur neue Controller; die Verarbeitung erfolgt
        // spaeter auf dem Unity-Hauptthread und wird pro Frame begrenzt.
        private static ModMenu? fcSpawnOwner;
        private static Harmony? fcSpawnHarmony;
        private readonly Queue<Component> fcPendingControllers = new Queue<Component>();
        private readonly HashSet<int> fcPendingIds = new HashSet<int>();
        private readonly HashSet<int> fcProcessedPoliceIds = new HashSet<int>();
        private bool fcInitialDiscoveryDone;
        private float fcNextPendingProcess;
        // Pro Controller nur einmal nach FC_AUTO-Markern suchen.
        private readonly Queue<Component> fcAutoPendingControllers = new Queue<Component>();
        private readonly HashSet<int> fcAutoSeenIds = new HashSet<int>();

        private static void FCNativeControllerStartPostfix(object __instance)
        {
            Component controller = __instance as Component;
            if (controller != null && fcSpawnOwner != null)
                fcSpawnOwner.FCQueueController(controller);
        }

        private void FCQueueController(Component controller)
        {
            if (controller == null) return;
            int id = controller.GetInstanceID();
            if (!fcProcessedPoliceIds.Contains(id) && fcPendingIds.Add(id))
            {
                fcPendingControllers.Enqueue(controller);
                FCQueueAutoLights(controller);
            }
        }

        private void FCQueueAutoLights(Component controller)
        {
            if (controller == null) return;
            int id = controller.GetInstanceID();
            if (fcAutoSeenIds.Add(id)) fcAutoPendingControllers.Enqueue(controller);
        }

        private void FCEnsureSpawnRegistration()
        {
            fcSpawnOwner = this;
            if (fcSpawnHarmony != null) return;
            try
            {
                Type type = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
                MethodInfo start = type == null ? null : AccessTools.Method(type, "Start");
                if (start == null) return;
                var harmony = new Harmony("de.notruf112.firecontrol.police-spawn-optimized");
                harmony.Patch(start, postfix: new HarmonyMethod(typeof(ModMenu), nameof(FCNativeControllerStartPostfix)));
                fcSpawnHarmony = harmony;
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[FireControl] Spawn-Hook: " + ex.Message);
            }
        }

        private static Transform? FCFindCarRoot(Transform from)
        {
            for (Transform t = from; t != null; t = t.parent)
                foreach (Component c in t.GetComponents<Component>())
                    if (c != null && c.GetType().FullName == "com.crenetic.N2019Plugins.Vehicle.Car")
                        return t;
            return null;
        }

        private static bool FCIsPolice(Transform root)
        {
            // Kein Erkennen ueber allgemein vorhandene Cockpit-/Kofferraum-Teile:
            // diese waren zuvor auch bei RTW, TLF, LF24 usw. vorhanden.
            string name = root.name.ToLowerInvariant();
            if (name == "pol" || name.StartsWith("pol(") ||
                name.StartsWith("pol_") || name.Contains("police") ||
                name.Contains("polizei")) return true;
            Transform visuals = root.Find("Visuals");
            if (visuals == null) return false;
            foreach (Transform child in visuals)
                if (child.name.IndexOf("policecar", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        // Phase 1: native Prefab-Verknuepfungen auslesen, ohne sie zu veraendern.
        // Damit kann der naechste Schritt generisch nach Transform-Pfad statt
        // anhand fest codierter Blitzer-Namen verbinden.
        private void FCDiagnoseNativePrefabLights()
        {
            if (fcVehiclePrefab == null) return;
            try
            {
                Transform signals = fcVehiclePrefab.transform.Find("LightSignals");
                if (signals == null) { ; return; }
                var report = new StringBuilder();
                report.AppendLine("FIRE CONTROL - POL_FC native LightSignals Referenzen");
                report.AppendLine("Nur Diagnose; keine Material- oder Emissionsaenderungen.");
                foreach (Component component in signals.GetComponentsInChildren<Component>(true))
                {
                    if (component == null || component is Transform) continue;
                    Type type = component.GetType();
                    if (type.FullName == null || !type.FullName.Contains("CarLight")) continue;
                    report.AppendLine("COMPONENT " + FCNativePath(component.transform, fcVehiclePrefab.transform) + " | " + type.FullName);
                    for (Type current = type; current != null && current != typeof(MonoBehaviour); current = current.BaseType)
                    {
                        foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (field.IsStatic) continue;
                            bool serialized = field.IsPublic || Attribute.IsDefined(field, typeof(SerializeField));
                            if (!serialized) continue;
                            object value;
                            try { value = field.GetValue(component); } catch { continue; }
                            if (value is Component c)
                                report.AppendLine("  REF " + field.Name + " => " + FCNativePath(c.transform, fcVehiclePrefab.transform) + " [" + c.GetType().Name + "]");
                            else if (value is GameObject go)
                                report.AppendLine("  REF " + field.Name + " => " + FCNativePath(go.transform, fcVehiclePrefab.transform));
                            else if (value is UnityEngine.Object obj)
                                report.AppendLine("  REF " + field.Name + " => " + obj.name + " [" + obj.GetType().Name + "]");
                            else if (value is System.Collections.IEnumerable values && !(value is string))
                            {
                                int index = 0;
                                foreach (object item in values)
                                {
                                    if (index >= 64) break;
                                    if (item is Component ic) report.AppendLine("  REF " + field.Name + "[" + index + "] => " + FCNativePath(ic.transform, fcVehiclePrefab.transform));
                                    else if (item is GameObject ig) report.AppendLine("  REF " + field.Name + "[" + index + "] => " + FCNativePath(ig.transform, fcVehiclePrefab.transform));
                                    index++;
                                }
                            }
                        }
                    }
                }
                string dir = Path.Combine(Paths.ConfigPath, "FireControl");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "POL_FC_NativeLightSignals.txt");
                ;
                ;
            }
            catch (Exception) { ; }
        }

        private static string FCNativePath(Transform item, Transform root)
        {
            var parts = new List<string>();
            for (Transform t = item; t != null; t = t.parent)
            {
                parts.Add(t.name);
                if (t == root) break;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private void FCScanRealPolice()
        {
            if (!fcRealPoliceEnabled) return;
            FCEnsureSpawnRegistration();
            // Nur einmal bereits vorhandene Controller suchen. Neue Controller
            // kommen anschliessend ueber den Start-Hook in die Warteschlange.
            if (!fcInitialDiscoveryDone)
            {
                fcInitialDiscoveryDone = true;
                Type type = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
                if (type != null)
                    foreach (UnityEngine.Object obj in UnityEngine.Object.FindObjectsByType(type, FindObjectsSortMode.None))
                        if (obj is Component component && component.gameObject.scene.IsValid())
                            FCQueueController(component);
            }
            // Maximal ein Kandidat pro Frame; keine grossen Registrierungs-Bursts.
            if (fcPendingControllers.Count == 0 || Time.unscaledTime < fcNextPendingProcess) return;
            fcNextPendingProcess = Time.unscaledTime + 0.05f;
            Component controller = fcPendingControllers.Dequeue();
            if (controller == null) return;
            fcPendingIds.Remove(controller.GetInstanceID());
            try
            {
                // Registrierung pro Controller nur einmal, auch bei erneutem Start()-Event.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                FCRegisterPoliceController(controller);
                watch.Stop();
                fcProcessedPoliceIds.Add(controller.GetInstanceID());
                if (watch.ElapsedMilliseconds >= 8)
                    UnityEngine.Debug.LogWarning("[FireControl INIT] Polizei " + controller.name + ": " + watch.ElapsedMilliseconds + " ms; Polizei-Warteschlange=" + fcPendingControllers.Count);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[FireControl] Polizeifahrzeug-Registrierung: " + ex.Message);
            }
        }

        private void FCRegisterPoliceController(Component controller)
        {
            if (controller == null || !controller.gameObject.scene.IsValid()) return;
            Transform? root = FCFindCarRoot(controller.transform);
            if (root == null || !FCIsPolice(root)) return;
            foreach (FCRealPoliceFlash existing in fcRealPolice)
                if (existing.Root == root) return;
            if (fcVehiclePrefab == null) FCLoadVehicle();
            if (fcVehiclePrefab == null) return;
            Type controllerType = controller.GetType();
            MethodInfo? getIndex = AccessTools.Method(controllerType, "GetLightIndex", new[] { typeof(string) });
            PropertyInfo? maskProperty = AccessTools.Property(controllerType, "Mask");
            FieldInfo? maskField = FCNativeField(controllerType, "Mask");
            if (getIndex == null || (maskProperty == null && maskField == null)) return;
            blueMaskProperty = maskProperty;
            blueMaskField = maskField;
            Transform? sourceVisuals = fcVehiclePrefab.transform.Find("Visuals");
            if (sourceVisuals == null) return;
                    Transform? targetVisuals = root.Find("Visuals");
                    if (targetVisuals == null) return;
                    int blueMask = 0;
                    foreach (string name in new[] { "Blaulicht", "Heckblaulicht" })
                    {
                        object? value = getIndex.Invoke(controller, new object[] { name });
                        if (value is int index && index >= 0 && index < 31) blueMask |= 1 << index;
                    }
                    if (blueMask == 0) return;
                    var entry = new FCRealPoliceFlash { Root = root, Controller = controller, BlueMask = blueMask };
                    // Alle Visuals uebernehmen, nicht nur Frontblitzer oder FC_STATIC_ADDONS.
                    FCMergeVisualTree(sourceVisuals, targetVisuals, entry);
                    // Weitere rein visuelle Prefab-Kinder ausserhalb von Visuals koennen
                    // unter FC_STATIC_ADDONS abgelegt werden; keine Fahrzeug-Scripts klonen.
                    Transform? staticSource = fcVehiclePrefab.transform.Find("FC_STATIC_ADDONS");
                    if (staticSource != null)
                    {
                        Transform? staticTarget = root.Find("FC_STATIC_ADDONS");
                        if (staticTarget == null)
                        {
                            FCCopyVisualTree(staticSource, root);
                            staticTarget = root.Find("FC_STATIC_ADDONS");
                            if (staticTarget != null) entry.Addons.Add(staticTarget.gameObject);
                        }
                        else FCMergeVisualTree(staticSource, staticTarget, entry);
                    }
                    // Die im POL_FC-Prefab vorhandene RTW-Matrix auch auf das
                    // echte Fahrzeug uebernehmen, falls dort noch keine existiert.
                    // Originale Matrix-Komponenten/Animationen bleiben erhalten.
                    Transform? matrix = root.Find("Matrix");
                    Transform? sourceMatrix = fcVehiclePrefab.transform.Find("Matrix");
                    if (matrix == null && sourceMatrix != null)
                    {
                        GameObject copiedMatrix = UnityEngine.Object.Instantiate(sourceMatrix.gameObject, root, false);
                        copiedMatrix.name = sourceMatrix.name;
                        matrix = copiedMatrix.transform;
                        entry.Addons.Add(copiedMatrix);
                    }
                    entry.MatrixRoot = matrix;
                    FCSetupPoliceMatrix(entry);
                    // Native Spielkurven statt eigener Emissions- und Blinksteuerung.
                    FCInstallNativePoliceLights(entry, fcVehiclePrefab.transform);
                    fcRealPolice.Add(entry);
                    FCUpdatePoliceMatrix(entry);

            fcVehicleStatus = "Polizeifahrzeuge registriert: " + fcRealPolice.Count;
        }

        // Die Spiel-DLL verwaltet Gruppen als Dictionary<string, CarLight[]>.
        // Nur vorhandene Gruppen ergaenzen: lightNames/lightIndices und Mask-Bits
        // bleiben dadurch unveraendert (wichtig fuer Spiel und Netzwerk).
        private static readonly BindingFlags FCNativeFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static Transform? FCNativeResolve(Transform source, Transform prefabRoot, Transform targetRoot)
        {
            var parts = new List<string>();
            for (Transform? t = source; t != null && t != prefabRoot; t = t.parent)
                parts.Add(t.name);
            if (source != prefabRoot && !FCNativeIsDescendant(source, prefabRoot)) return null;
            Transform? result = targetRoot;
            for (int i = parts.Count - 1; i >= 0 && result != null; i--)
                result = result.Find(parts[i]);
            return result;
        }

        private static bool FCNativeIsDescendant(Transform item, Transform ancestor)
        {
            for (Transform? t = item; t != null; t = t.parent)
                if (t == ancestor) return true;
            return false;
        }

        private static FieldInfo? FCNativeField(Type type, string name)
        {
            for (Type? t = type; t != null; t = t.BaseType)
            {
                FieldInfo? f = t.GetField(name, FCNativeFlags | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        private static void FCNativeCopySerialized(Component source, Component target)
        {
            for (Type? t = source.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                foreach (FieldInfo f in t.GetFields(FCNativeFlags | BindingFlags.DeclaredOnly))
                {
                    if (f.IsStatic || f.IsInitOnly || f.Name == "lightMeshes" || f.Name == "lights") continue;
                    if (!f.IsPublic && !Attribute.IsDefined(f, typeof(SerializeField))) continue;
                    f.SetValue(target, f.GetValue(source));
                }
        }

        private static IEnumerable<string> FCNativeTableKeys(System.Collections.IDictionary table)
        {
            foreach (object key in table.Keys) yield return Convert.ToString(key) ?? "<null>";
        }

        // Automatische Zuordnung fuer aus Unity exportierte CarLightCurve-Komponenten,
        // deren AbstractLight.lightMeshes im Bundle nicht serialisiert wurde.
        // Nur Renderer im Visuals-Zweig und nur explizit benannte Blaulicht-Meshes.
        private static string FCNativeNormalize(string value)
        {
            return (value ?? "").ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
        }

        private static bool FCNativeBlueRenderer(Renderer renderer)
        {
            if (renderer == null) return false;
            string name = FCNativeNormalize(renderer.name);
            if (name.Contains("blaulicht") || name.Contains("frontblitz") ||
                name.Contains("heckblitz") || name.Contains("emergency") ||
                name.Contains("strobo") || name.Contains("blitzer")) return true;
            return false;
        }

        private static int FCNativeMatchScore(string sourceName, string rendererName)
        {
            string src = FCNativeNormalize(sourceName);
            string dst = FCNativeNormalize(rendererName);
            if (!FCNativeBlueRendererName(dst)) return -100;
            bool roof = src.Contains("blaulicht") && !src.Contains("frontblitz");
            bool plate = src.Contains("nummernschild");
            bool side = src.Contains("seitlich");
            bool rear = src.Contains("hinten") || src.Contains("heck");
            bool front = src.Contains("frontblitz") && !rear;
            bool dstRoof = dst.Contains("blaulicht");
            bool dstSide = dst.Contains("seitlich") || dst.Contains("side");
            bool dstRear = dst.Contains("hinten") || dst.Contains("heck") || dst.Contains("rear") || dst.Contains("emergencyb") || dst.Contains("blitzerb");
            bool dstFront = dst.Contains("front") || dst.Contains("emergencyf") || dst.Contains("blitzerf");
            bool dstPlate = dst.Contains("nummernschild") || dst.Contains("plate") || dst.Contains("kennzeichen");
            int score = 0;
            if (roof)
            {
                if (!dstRoof) return -100;
                score += 12;
                bool left = src.EndsWith("l") || src.EndsWith("links");
                bool right = src.EndsWith("r") || src.EndsWith("rechts");
                if (left && (dst.EndsWith("l") || dst.Contains("links"))) score += 14;
                else if (right && (dst.EndsWith("r") || dst.Contains("rechts"))) score += 14;
                else if (left || right) return -100;
            }
            else
            {
                if (dstRoof) return -100;
                if (rear) { if (!dstRear) return -100; score += 12; }
                else if (front) { if (!dstFront || dstRear) return -100; score += 12; }
                if (side) { if (dstSide) score += 12; else return -100; }
                else if (dstSide) score -= 6;
                if (plate) { if (dstPlate) score += 12; else score -= 5; }
                else if (dstPlate) score -= 4;
            }
            if (src == dst || dst.Contains(src)) score += 20;
            return score;
        }

        private static bool FCNativeBlueRendererName(string name)
        {
            return name.Contains("blaulicht") || name.Contains("frontblitz") ||
                name.Contains("heckblitz") || name.Contains("emergency") ||
                name.Contains("strobo") || name.Contains("blitzer");
        }

        // Pfadunabhaengige Suche: findet alle gleichnamigen Gruppen unter Visuals,
        // auch unter animierten Tueren, Heckklappen und beliebigen Zwischenobjekten.
        private static List<Transform> FCFindLightGroups(Transform root, string name)
        {
            var result = new List<Transform>();
            if (root == null || string.IsNullOrWhiteSpace(name)) return result;
            string wanted = name.Trim();
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                if (string.Equals(t.name.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                    result.Add(t);
            return result;
        }

        // V3: Zuordnung ueber den gesamten Hierarchiepfad statt nur renderer.name.
        // Bei den Emergency-Gruppen die aktivierten Kinder nehmen; die
        // Gruppen-Renderer selbst sind laut Diagnose deaktiviert.
        private static Renderer[] FCNativeAutoMeshes(Component source, Transform targetRoot, HashSet<Renderer> occupied)
        {
            Transform? visuals = targetRoot.Find("Visuals");
            if (visuals == null) return new Renderer[0];
            string src = FCNativeNormalize(source.name);
            string? group = null;
            bool roof = src.Contains("blaulicht") && !src.Contains("frontblitz");
            if (roof)
            {
                if (src.EndsWith("l") || src.EndsWith("links")) group = "L_blaulicht_L";
                else if (src.EndsWith("r") || src.EndsWith("rechts")) group = "L_blaulicht_R";
            }
            else if (src.Contains("nummernschild") && (src.Contains("hinten") || src.Contains("heck")))
                group = "L_emergency_B_2_blue";
            else if (src.Contains("nummernschild"))
                group = "L_emergency_F_2_blue";
            else if (src.Contains("seitlich"))
                group = "L_emergency_F_3_blue"; // vorlaeufige Zuordnung: im Spiel pruefen
            else if (src.Contains("frontblitz"))
                group = "L_emergency_F_blue";
            if (group == null) return new Renderer[0];

            var found = new List<Renderer>();
            foreach (Transform node in FCFindLightGroups(visuals, group))
            {
                foreach (Renderer r in node.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null || !r.enabled || occupied.Contains(r)) continue;
                    if (!r.gameObject.activeInHierarchy) continue;
                    if (!found.Contains(r)) found.Add(r);
                }
            }
            return found.ToArray();
        }

        // Diagnose vor der Zuordnung: zeigt auch deaktivierte und nicht passend benannte Renderer.
        // Dadurch sehen wir, ob die Visuals ueberhaupt angekommen sind und welche Namen sie haben.
        private void FCNativeDumpBlueRenderers(Transform targetRoot)
        {
            Transform? visuals = targetRoot.Find("Visuals");
            if (visuals == null)
            {
                ;
                return;
            }
            Renderer[] renderers = visuals.GetComponentsInChildren<Renderer>(true);
            ;
            int shown = 0;
            foreach (Renderer r in renderers)
            {
                if (r == null) continue;
                string normalized = FCNativeNormalize(r.name);
                // Auch L_...blue erfassen: solche Namen wurden bisher uebersehen.
                bool candidate = FCNativeBlueRendererName(normalized) ||
                    normalized.Contains("blue") || normalized.Contains("blau") ||
                    normalized.Contains("light") || normalized.Contains("licht");
                if (!candidate) continue;
                ;
                if (++shown >= 100)
                {
                    ;
                    break;
                }
            }
            ;
        }

        private static int FCNativeSpecificity(string name)
        {
            string n = FCNativeNormalize(name);
            return (n.Contains("hinten") ? 10 : 0) +
                   (n.Contains("nummernschild") ? 10 : 0) +
                   (n.Contains("seitlich") ? 10 : 0) +
                   (n.Contains("blaulicht") ? 5 : 0);
        }

        // Native Spiel-Kurven zur Laufzeit erzeugen: funktioniert auch mit leerer
        // AssetRipper-Dummyklasse CarLightCurve im Unity-Editor.
        private static AnimationCurve FCPoliceFlashCurve(int phase)
        {
            // Harte Schaltkanten statt der originalen Dreieckskurve (weisses Auf-/Abdimmen).
            float offset = (phase % 2) * 0.24f;
            float[] times = { 0f, .035f, .080f, .115f, .160f, .195f, .48f };
            float[] values = { 0f, 1f, 0f, 1f, 0f, 0f, 0f };
            var keys = new List<Keyframe>();
            for (int i = 0; i < times.Length; i++)
            {
                float t = times[i] + offset;
                if (t >= 0.96f) continue;
                keys.Add(new Keyframe(t, values[i]));
            }
            keys.Add(new Keyframe(1f, 0f));
            // Constant tangents: echte harte Blitze, keine linearen Rampen.
            for (int i = 0; i < keys.Count; i++)
            {
                Keyframe k = keys[i];
                k.inTangent = float.PositiveInfinity;
                k.outTangent = float.PositiveInfinity;
                keys[i] = k;
            }
            AnimationCurve curve = new AnimationCurve(keys.ToArray());
            curve.preWrapMode = WrapMode.Loop;
            curve.postWrapMode = WrapMode.Loop;
            return curve;
        }

        // Konfigurierbare, voneinander entkoppelte Warnlichtmuster (keine OEM-Kurven).
        // Eine gemeinsame 2.4-s-Periode mit unterschiedlichen Impulspositionen.
        private static AnimationCurve FCIndependentFlashCurve(string name, int side)
        {
            string n = name.ToLowerInvariant();
            float[] starts;
            float width;
            if (n.Contains("heckabsicherung"))
            {
                // Two fast double flashes LEFT followed immediately by RIGHT.
                // 0.64s cycle: L L L, R R R, and repeat without a long pause.
                starts = side == 0
                    ? new float[] { .025f, .095f, .165f }
                    : new float[] { .345f, .415f, .485f };
                width = .036f;
            }
            else if (n.Contains("seitlich")) { starts = new float[] { .54f, .69f, 1.73f, 1.88f }; width = .055f; }
            else if (n.Contains("nummernschild_hinten")) { starts = new float[] { .90f, 1.07f }; width = .065f; }
            else if (n.Contains("nummernschild")) { starts = new float[] { .20f, .36f, 1.38f, 1.54f }; width = .055f; }
            else { starts = new float[] { .04f, .14f, .25f, 1.16f, 1.26f, 1.37f }; width = .045f; }
            var keys = new List<Keyframe> { new Keyframe(0f, 0f) };
            foreach (float t in starts)
            {
                keys.Add(new Keyframe(t, 1f));
                keys.Add(new Keyframe(t + width, 0f));
            }
            keys.Add(new Keyframe(n.Contains("heckabsicherung") ? .64f : 2.4f, 0f));
            for (int i = 0; i < keys.Count; i++)
            {
                Keyframe k = keys[i];
                k.inTangent = float.PositiveInfinity;
                k.outTangent = float.PositiveInfinity;
                keys[i] = k;
            }
            var curve = new AnimationCurve(keys.ToArray());
            curve.preWrapMode = WrapMode.Loop;
            curve.postWrapMode = WrapMode.Loop;
            return curve;
        }

        private static Renderer[] FCPoliceRenderers(Transform root, string group,
            HashSet<Renderer> occupied)
        {
            Transform visuals = root.Find("Visuals");
            var result = new List<Renderer>();
            if (visuals == null) return result.ToArray();
            foreach (Transform node in FCFindLightGroups(visuals, group))
            {
                foreach (Renderer renderer in node.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer == null || occupied.Contains(renderer) || !renderer.enabled) continue;
                    if (!result.Contains(renderer)) result.Add(renderer);
                }
            }
            return result.ToArray();
        }

        // Frontblitzer-only: eigene Materialinstanzen, damit die Emissionstextur
        // die per originalem CarLightCurve gesetzte blaue _EmissionColor nicht
        // mit Rot/Pink multipliziert. Originalmaterialien bleiben unveraendert.
        private void FCPrepareFrontFlashMaterials(Renderer[] renderers)
        {
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null) continue;
                try
                {
                    Material[] materials = renderer.materials; // Instanzen nur fuer diesen Renderer
                    int changed = 0;
                    foreach (Material material in materials)
                    {
                        if (material == null || !material.HasProperty("_EmissionColor")) continue;
                        material.EnableKeyword("_EMISSION");
                        if (material.HasProperty("_EmissionMap"))
                            material.SetTexture("_EmissionMap", null);
                        // Grundwert wird durch das originale Spiel mit
                        // MaterialPropertyBlock bei jedem Blinkimpuls ueberschrieben.
                        material.SetColor("_EmissionColor", Color.black);
                        changed++;
                    }
                    ;
                }
                catch (Exception)
                {
                    ;
                }
            }
        }

        // Universelle POL_FC-Registrierung: echte Renderer-Referenzen haben Vorrang.
        // Nicht eindeutig aufloesbare Leuchten werden protokolliert statt falsch verdrahtet.
        private static string FCAutoPath(Transform t, Transform root)
        {
            var parts = new List<string>();
            for (Transform n = t; n != null && n != root; n = n.parent) parts.Insert(0, n.name.Trim());
            return string.Join("/", parts.ToArray());
        }

        private static Transform? FCAutoResolve(Transform root, string path)
        {
            Transform current = root;
            foreach (string part in path.Split('/'))
            {
                Transform? next = null;
                foreach (Transform child in current)
                    if (string.Equals(child.name.Trim(), part.Trim(), StringComparison.OrdinalIgnoreCase))
                    { next = child; break; }
                if (next == null) return null;
                current = next;
            }
            return current;
        }

        private static Renderer[] FCAutoMapRenderers(Component donor, Transform prefabRoot,
            Transform liveRoot, FieldInfo meshesField, HashSet<Renderer> occupied,
            string legacyGroup, StringBuilder report)
        {
            var result = new List<Renderer>();
            Renderer[]? references = meshesField.GetValue(donor) as Renderer[];
            if (references != null && references.Length > 0)
            {
                foreach (Renderer original in references)
                {
                    if (original == null || !original.transform.IsChildOf(prefabRoot)) continue;
                    string path = FCAutoPath(original.transform, prefabRoot);
                    Transform? resolved = FCAutoResolve(liveRoot, path);
                    Renderer? live = resolved == null ? null : resolved.GetComponent(original.GetType()) as Renderer;
                    if (live != null && !occupied.Contains(live) && !result.Contains(live)) result.Add(live);
                    else report.AppendLine("REFERENZ NICHT AUFGELOEST | " + donor.name + " | " + path);
                }
                if (result.Count > 0) return result.ToArray();
            }
            // Explizit benannte Standardgruppen sind ein kompatibler Fallback.
            if (!string.IsNullOrEmpty(legacyGroup))
                foreach (Renderer r in FCPoliceRenderers(liveRoot, legacyGroup, occupied))
                    if (!result.Contains(r)) result.Add(r);
            if (result.Count > 0) return result.ToArray();

            // Generische, priorisierte Zuordnung: nur die engste Leuchtengruppe
            // auswerten, nicht uebergeordnete Tueren/Visuals mit allen Renderern.
            // Bei fehlenden serialisierten lightMeshes werden Name, Einbauort und
            // Materialnamen kombiniert. Keine mehrdeutigen Gruppen blind verbinden.
            Transform visuals = liveRoot.Find("Visuals");
            if (visuals == null) return result.ToArray();
            string control = FCNativeNormalize(donor.name);
            bool rear = control.Contains("heck") || control.Contains("rear") || control.Contains("back");
            bool warning = control.Contains("warn") || control.Contains("absicherung") || control.Contains("warning");
            var ranked = new List<Transform>();
            int best = 0;
            foreach (Transform t in visuals.GetComponentsInChildren<Transform>(true))
            {
                string n = FCNativeNormalize(t.name);
                if (!n.StartsWith("l") || !(n.Contains("warning") || n.Contains("warn") || n.Contains("emergency") || n.Contains("blitz"))) continue;
                // Nur Leuchtengruppen, nicht einzelne Frontblitzer oder deren Eltern.
                if (n.Contains("frontblitzer") || n.Contains("heckblitzer")) continue;
                Renderer[] renderers = t.GetComponentsInChildren<Renderer>(true);
                bool usable = false;
                foreach (Renderer r in renderers)
                    if (r != null && r.enabled && !occupied.Contains(r)) { usable = true; break; }
                if (!usable) continue;
                string path = FCNativeNormalize(FCAutoPath(t, visuals));
                int score = 0;
                if (warning && (n.Contains("warning") || n.Contains("warn"))) score += 12;
                // LOD0/LOD1 sind Karosserie-/Darstellungsgruppen, keine sichere
                // Zuordnung zu den eigentlichen Warnleuchten. Nicht blind verbinden.
                if (n.Contains("lod") || n.Contains("body") || n.Contains("mesh")) score -= 30;
                // Eigenstaendige Leuchtengruppen mit Farbkennzeichnung bevorzugen.
                if (n.Contains("orange") || n.Contains("amber") || n.Contains("gelb") || n.Contains("yellow")) score += 10;
                if (n.Contains("blue") || n.Contains("blau")) score += warning ? -8 : 0;
                // Der eigentliche Leuchtenträger liegt oft unter einer animierten Tuer.
                // Das ist eine generische Hierarchie-Eigenschaft, kein Fahrzeug-Sonderfall.
                if (path.Contains("door") && !n.Contains("lod")) score += 3;
                if (warning && n.Contains("emergency")) score -= 8;
                if (!warning && n.Contains("emergency")) score += 6;
                if (rear && (path.Contains("doorb") || path.Contains("rear") || path.Contains("heck"))) score += 8;
                if (rear && (path.Contains("doorlf") || path.Contains("doorrf"))) score -= 6;
                if (control.Contains("rot") && (n.Contains("red") || n.Contains("rot"))) score += 4;
                if (control.Contains("orange") && n.Contains("orange")) score += 4;
                // Auch bei abweichender Farbbenennung (Rot/Orange) nicht ausschliessen.
                if (score <= 0) continue;
                report.AppendLine("KANDIDAT | " + donor.name + " | " + FCAutoPath(t, visuals) + " | Score=" + score);
                if (score > best) { best = score; ranked.Clear(); }
                if (score == best) ranked.Add(t);
            }
            if (ranked.Count == 0)
                report.AppendLine("KEINE VISUAL-KANDIDATEN | " + donor.name);
            else
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Transform t in ranked) names.Add(t.name.Trim());
                if (names.Count == 1)
                {
                    foreach (Transform t in ranked)
                        foreach (Renderer r in t.GetComponentsInChildren<Renderer>(true))
                            if (r != null && r.enabled && !occupied.Contains(r) && !result.Contains(r)) result.Add(r);
                    report.AppendLine("AUTO-MATCH | " + donor.name + " | Gruppe=" + string.Join(",", new List<string>(names).ToArray()) + " | Score=" + best + " | Renderer=" + result.Count);
                }
                else report.AppendLine("MEHRDEUTIGE VISUALS | " + donor.name + " | " + string.Join(",", new List<string>(names).ToArray()));
            }
            return result.ToArray();
        }

        private void FCInstallNativePoliceLights(FCRealPoliceFlash entry, Transform prefabRoot)
        {
            var report = new StringBuilder();
            report.AppendLine("FIRE CONTROL - AUTOMATISCHE CARLIGHT REGISTRIERUNG");
            report.AppendLine("Zeit: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            report.AppendLine("Fahrzeug: " + entry.Root.name);
            try
            {
                Type curveType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightCurve");
                if (curveType == null) { report.AppendLine("FEHLER | CarLightCurve-Typ fehlt"); return; }
                FieldInfo? tableField = FCNativeField(entry.Controller.GetType(), "carLights");
                FieldInfo? meshesField = FCNativeField(curveType, "lightMeshes");
                FieldInfo? lightsField = FCNativeField(curveType, "lights");
                FieldInfo? kindField = FCNativeField(curveType, "lightType");
                if (tableField == null || meshesField == null || lightsField == null || kindField == null)
                { report.AppendLine("FEHLER | CarLightController API unvollstaendig"); return; }
                var table = tableField.GetValue(entry.Controller) as System.Collections.IDictionary;
                if (table == null) { report.AppendLine("FEHLER | carLights-Tabelle fehlt"); return; }
                var occupied = new HashSet<Renderer>();
                foreach (System.Collections.DictionaryEntry pair in table)
                    if (pair.Value is Array array)
                        foreach (object obj in array)
                            if (obj is Component c)
                            {
                                Renderer[]? existing = meshesField.GetValue(c) as Renderer[];
                                if (existing != null) foreach (Renderer r in existing) if (r != null) occupied.Add(r);
                            }
                var legacy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                    { "CarLight_Frontblitzer_Nummernschild_Hinten", "L_emergency_B_2_blue" },
                    { "CarLight_Frontblitzer_Seitlich", "L_emergency_F_3_blue" },
                    { "CarLight_Frontblitzer_Nummernschild", "L_emergency_F_2_blue" },
                    { "CarLight_Frontblitzer", "L_emergency_F_blue" }
                };
                var pending = new List<Component>();
                var pendingGroups = new List<string>();
                GameObject staging = new GameObject("FC_NATIVE_AUTO_LIGHTS");
                staging.SetActive(false);
                staging.transform.SetParent(entry.Controller.transform, false);
                entry.NativeObjects.Add(staging);
                Component[] donors = prefabRoot.GetComponentsInChildren(curveType, true);
                foreach (Component donor in donors)
                {
                    if (donor == null) continue;
                    string name = donor.name.Trim();
                    bool standard = legacy.ContainsKey(name);
                    string? fallback = standard ? legacy[name] : null;
                    // Schon im Originalcontroller vorhandene Namen nicht duplizieren.
                    bool duplicate = false;
                    foreach (System.Collections.DictionaryEntry pair in table)
                        if (pair.Value is Array arr)
                            foreach (object item in arr)
                                if (item is Component c && string.Equals(c.name.Trim(), name, StringComparison.OrdinalIgnoreCase))
                                    duplicate = true;
                    if (duplicate) { report.AppendLine("ORIGINAL BELASSEN | " + name); continue; }
                    Renderer[] mapped = FCAutoMapRenderers(donor, prefabRoot, entry.Root, meshesField, occupied, fallback ?? "", report);
                    if (mapped.Length == 0) { report.AppendLine("NICHT ZUGEORDNET | " + name + " | Renderer fehlen oder mehrdeutig"); continue; }
                    string group = Convert.ToString(kindField.GetValue(donor))?.Trim() ?? "";
                    if (string.IsNullOrEmpty(group) || !table.Contains(group))
                    {
                        if (!table.Contains("Blaulicht")) { report.AppendLine("KEINE SCHALTGRUPPE | " + name + " | " + group); continue; }
                        report.AppendLine("GRUPPEN-FALLBACK | " + name + " | " + group + " -> Blaulicht");
                        group = "Blaulicht";
                    }
                    if (!(table[group] is Array)) { report.AppendLine("UNGUELTIGE SCHALTGRUPPE | " + name + " | " + group); continue; }
                    bool rearWarning = name.IndexOf("Heckabsicherung", StringComparison.OrdinalIgnoreCase) >= 0;
                    // Bei Heckabsicherung jeden Renderer separat steuern, damit links/rechts wechseln.
                    int parts = rearWarning ? mapped.Length : 1;
                    MethodInfo assign = AccessTools.Method(curveType, "AssignCurve", new[] { typeof(AnimationCurve) });
                    if (assign == null) { report.AppendLine("FEHLER | AssignCurve fehlt | " + name); continue; }
                    for (int part = 0; part < parts; part++)
                    {
                        GameObject node = new GameObject(parts > 1 ? name + "_" + part : name);
                        node.transform.SetParent(staging.transform, false);
                        Component native = node.AddComponent(curveType);
                        FCNativeCopySerialized(donor, native);
                        kindField.SetValue(native, group);
                        Renderer[] targets = rearWarning ? new Renderer[] { mapped[part] } : mapped;
                        meshesField.SetValue(native, targets);
                        lightsField.SetValue(native, new Light[0]);
                        int flashSide = part % 2;
                        if (rearWarning && mapped.Length > 1)
                        {
                            float localX = entry.Root.InverseTransformPoint(mapped[part].bounds.center).x;
                            if (Mathf.Abs(localX) > 0.06f) flashSide = localX < 0f ? 0 : 1;
                        }
                        assign.Invoke(native, new object[] { FCIndependentFlashCurve(name, flashSide) });
                        if (rearWarning || standard ||
                            name.IndexOf("Rot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Orange", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Blau", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Blitz", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            FieldInfo? color = FCNativeField(curveType, "emissiveColor");
                            FieldInfo? strength = FCNativeField(curveType, "emissiveStrength");
                            if (color != null)
                            {
                                string lowerName = name.ToLowerInvariant();
                                Color selected = rearWarning || lowerName.Contains("orange") || lowerName.Contains("amber")
                                    ? new Color(1f, .43f, .005f, 1f)
                                    : lowerName.Contains("rot") || lowerName.Contains("red")
                                        ? new Color(1f, .025f, .008f, 1f)
                                        : new Color(.10f, .43f, 1f, 1f);
                                color.SetValue(native, selected);
                            }
                            if (strength != null) strength.SetValue(native, 10f);
                            FCPrepareFrontFlashMaterials(targets);
                        }
                        if (rearWarning)
                        {
                            if (native is Behaviour rearCurve)
                            {
                                entry.RearWarningCurves.Add(rearCurve);
                                rearCurve.enabled = false;
                            }
                        }
                        else
                        {
                            pending.Add(native);
                            pendingGroups.Add(group);
                        }
                        report.AppendLine("ASYNC-BLITZ | " + name + " | Teil=" + part + " | Renderer=" + targets.Length + " | Periode=" + (rearWarning ? "0.64s" : "2.4s"));
                    }
                    foreach (Renderer r in mapped) occupied.Add(r);
                    report.AppendLine("REGISTRIERT | " + name + " | Gruppe=" + group + " | Renderer=" + mapped.Length + " | Modus=Asynchron");
                }
                for (int i = 0; i < pending.Count; i++)
                {
                    string group = pendingGroups[i];
                    Array? old = table[group] as Array;
                    if (old == null) continue;
                    if (!entry.NativeOriginalGroups.ContainsKey(group)) entry.NativeOriginalGroups[group] = old;
                    Array combined = Array.CreateInstance(old.GetType().GetElementType()!, old.Length + 1);
                    Array.Copy(old, combined, old.Length);
                    combined.SetValue(pending[i], old.Length);
                    table[group] = combined;
                }
                staging.SetActive(true);
                FCSetRearWarning(entry, entry.RearWarningEnabled);
                FieldInfo? maskField = FCNativeField(entry.Controller.GetType(), "Mask");
                PropertyInfo maskProperty = entry.Controller.GetType().GetProperty("Mask", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object? rawMask = maskProperty != null ? maskProperty.GetValue(entry.Controller, null) : maskField?.GetValue(entry.Controller);
                int mask = rawMask == null ? 0 : Convert.ToInt32(rawMask);
                MethodInfo getIndex = AccessTools.Method(entry.Controller.GetType(), "GetLightIndex", new Type[] { typeof(string) });
                for (int i = 0; i < pending.Count; i++)
                {
                    object? index = getIndex?.Invoke(entry.Controller, new object[] { pendingGroups[i] });
                    bool on = index is int idx && idx >= 0 && idx < 31 && (mask & (1 << idx)) != 0;
                    if (pending[i] is Behaviour behaviour) behaviour.enabled = on;
                }
                report.AppendLine("GESAMT REGISTRIERT: " + pending.Count);
            }
            catch (Exception ex) { report.AppendLine("FEHLER | " + ex); ; }
            finally
            {
                try {
                    string folder = Path.Combine(Paths.ConfigPath, "FireControl");
                    Directory.CreateDirectory(folder);
                    ;
                    ;
                } catch (Exception) { ; }
            }
        }

        // Universelle Zusatzleuchten: auf JEDEM Fahrzeug mit CarLightController.
        // Konvention: LightSignals/Controllable/Blaulicht/FC_AUTO_<Name>
        // und Visuals/FC_AUTO_<Name>. Nur explizit markierte Leuchten werden angefasst.
        private readonly Dictionary<Component, HashSet<string>> fcAutoInstalled =
            new Dictionary<Component, HashSet<string>>();
        private void FCScanAutoLights()
        {
            // Pro Update hoechstens einen neuen Controller bearbeiten.
            // Keine globale FindObjectsByType-Suche mehr.
            if (fcAutoPendingControllers.Count == 0) return;
            Component queuedController = fcAutoPendingControllers.Dequeue();
            if (queuedController == null || !queuedController.gameObject.scene.IsValid()) return;
            // Billiger Vorfilter: die meisten Fahrzeuge besitzen keine FC_AUTO_-Marker.
            // Vorher kostete selbst deren wirkungslose Registrierung etwa 40 ms pro Frame.
            // Der Check erfolgt erst bei der Verarbeitung, damit spaet hinzugefuegte
            // Marker aus dem Start-Frame weiterhin erkannt werden.
            Transform? autoGroup = queuedController.transform.Find("Blaulicht");
            if (autoGroup == null) return;
            bool hasAutoMarker = false;
            foreach (Transform marker in autoGroup)
            {
                if (marker.name.StartsWith("FC_AUTO_", StringComparison.OrdinalIgnoreCase))
                { hasAutoMarker = true; break; }
            }
            if (!hasAutoMarker) return;
            var autoWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Type controllerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
                Type curveType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightCurve");
                if (controllerType == null || curveType == null) return;
                FieldInfo? tableField = FCNativeField(controllerType, "carLights");
                FieldInfo? meshesField = FCNativeField(curveType, "lightMeshes");
                FieldInfo? lightsField = FCNativeField(curveType, "lights");
                FieldInfo? kindField = FCNativeField(curveType, "lightType");
                FieldInfo? colorField = FCNativeField(curveType, "emissiveColor");
                FieldInfo? strengthField = FCNativeField(curveType, "emissiveStrength");
                MethodInfo assign = AccessTools.Method(curveType, "AssignCurve", new[] { typeof(AnimationCurve) });
                if (tableField == null || meshesField == null || lightsField == null ||
                    kindField == null || colorField == null || strengthField == null || assign == null) return;
                foreach (Component controller in new Component[] { queuedController })
                {
                    Transform? root = FCFindCarRoot(controller.transform);
                    if (root == null) continue;
                    Transform visuals = root.Find("Visuals");
                    Transform group = controller.transform.Find("Blaulicht");
                    if (visuals == null || group == null) continue;
                    var table = tableField.GetValue(controller) as System.Collections.IDictionary;
                    if (table == null || !table.Contains("Blaulicht")) continue;
                    Array? original = table["Blaulicht"] as Array;
                    if (original == null) continue;
                    HashSet<string> installed;
                    if (!fcAutoInstalled.TryGetValue(controller, out installed))
                    {
                        installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        fcAutoInstalled.Add(controller, installed);
                    }
                    foreach (Transform marker in group)
                    {
                        if (!marker.name.StartsWith("FC_AUTO_", StringComparison.OrdinalIgnoreCase) ||
                            installed.Contains(marker.name)) continue;
                        var targets = FCFindLightGroups(visuals, marker.name);
                        if (targets.Count == 0) continue;
                        var meshList = new List<Renderer>();
                        foreach (Transform target in targets)
                            foreach (Renderer r in target.GetComponentsInChildren<Renderer>(true))
                                if (r != null && r.enabled && !meshList.Contains(r)) meshList.Add(r);
                        Renderer[] meshes = meshList.ToArray();
                        if (meshes.Length == 0) continue;
                        Component donor = marker.GetComponent(curveType);
                        if (donor == null)
                        {
                            ;
                            installed.Add(marker.name);
                            continue;
                        }
                        // Marker selbst bleibt unveraendert; eine neue native Komponente
                        // wird in die bestehende Blaulicht-Gruppe eingetragen.
                        GameObject node = new GameObject("FC_AUTO_RUNTIME_" + marker.name);
                        node.SetActive(false);
                        node.transform.SetParent(group, false);
                        try
                        {
                            Component native = node.AddComponent(curveType);
                            FCNativeCopySerialized(donor, native);
                            kindField.SetValue(native, "Blaulicht");
                            meshesField.SetValue(native, meshes);
                            lightsField.SetValue(native, new Light[0]);
                            // Originalkurve des Markers unveraendert lassen.
                            colorField.SetValue(native, new Color(.082f, .357f, 1f, 1f));
                            strengthField.SetValue(native, 10f);
                            FCPrepareFrontFlashMaterials(meshes);
                            Array? current = table["Blaulicht"] as Array;
                            if (current == null) { UnityEngine.Object.Destroy(node); continue; }
                             Array combined = Array.CreateInstance(current.GetType().GetElementType()!, current.Length + 1);
                            Array.Copy(current, combined, current.Length);
                            combined.SetValue(native, current.Length);
                            table["Blaulicht"] = combined;
                            node.SetActive(true);
                            // Originalcontroller entscheidet, ob die Gruppe gerade an ist.
                            MethodInfo indexMethod = AccessTools.Method(controllerType, "GetLightIndex", new[] { typeof(string) });
                            FieldInfo? maskField = FCNativeField(controllerType, "Mask");
                            PropertyInfo maskProperty = AccessTools.Property(controllerType, "Mask");
                            object? idxRaw = indexMethod == null ? null : indexMethod.Invoke(controller, new object[] { "Blaulicht" });
                            object? maskRaw = maskProperty != null ? maskProperty.GetValue(controller, null) :
                                maskField != null ? maskField.GetValue(controller) : null;
                            int idx = idxRaw is int ? (int)idxRaw : -1;
                            bool on = idx >= 0 && idx < 31 && maskRaw != null &&
                                (Convert.ToInt32(maskRaw) & (1 << idx)) != 0;
                            if (native is Behaviour behaviour) behaviour.enabled = on;
                            installed.Add(marker.name);
                            ;
                        }
                        catch (Exception)
                        {
                            UnityEngine.Object.Destroy(node);
                            installed.Add(marker.name);
                            ;
                        }
                    }
                }
            }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[FireControl INIT] Zusatzlichter: " + ex.Message); }
            finally
            {
                autoWatch.Stop();
                if (autoWatch.ElapsedMilliseconds >= 8)
                    UnityEngine.Debug.LogWarning("[FireControl INIT] Zusatzlichter " + queuedController.name + ": " + autoWatch.ElapsedMilliseconds + " ms; Licht-Warteschlange=" + fcAutoPendingControllers.Count);
            }
        }

        // Die Matrix ist unabhaengig vom Blaulicht. Das physische Panel bleibt
        // bereits beim Spawn sichtbar. Die Cockpit-Taste steuert den nativen Controller.
        private void FCUpdatePoliceMatrix(FCRealPoliceFlash entry)
        {
            if (entry.MatrixRoot == null) return;
            if (!entry.MatrixRoot.gameObject.activeSelf) entry.MatrixRoot.gameObject.SetActive(true);
            if (entry.MatrixPanel != null && !entry.MatrixPanel.gameObject.activeSelf)
                entry.MatrixPanel.gameObject.SetActive(true);
            if (entry.MatrixPanel == null || entry.MatrixController == null) return;

            // Blaulichtstatus nur 10x/s pruefen, statt in JEDEM Frame
            // erneut MemberInfo ueber Reflection aufzusuchen. Aenderungen
            // werden weiterhin sofort (max. 100 ms) repariert.
            try
            {
                float now = Time.unscaledTime;
                if (now >= entry.MatrixNextMaskCheck)
                {
                    entry.MatrixNextMaskCheck = now + 0.10f;
                    if (entry.MatrixBlueMaskProperty == null && entry.MatrixBlueMaskField == null)
                    {
                        entry.MatrixBlueMaskProperty = AccessTools.Property(entry.Controller.GetType(), "Mask");
                        entry.MatrixBlueMaskField = FCNativeField(entry.Controller.GetType(), "Mask");
                    }
                    object raw = entry.MatrixBlueMaskProperty != null
                        ? entry.MatrixBlueMaskProperty.GetValue(entry.Controller, null)
                        : entry.MatrixBlueMaskField?.GetValue(entry.Controller);
                    if (raw != null)
                    {
                        int currentMask = Convert.ToInt32(raw);
                        if (!entry.MatrixLastBlueMask.HasValue || entry.MatrixLastBlueMask.Value != currentMask)
                        {
                            entry.MatrixLastBlueMask = currentMask;
                            entry.MatrixRepairUntil = now + 1.5f;
                            // Die native Blaulicht-Umschaltung hat in diesem Frame
                            // bereits Arbeit verursacht. Keinen weiteren Collider-/
                            // Reflection-Scan in denselben Frame legen.
                            entry.MatrixNextInteractionCheck = now + 0.35f;
                            // Das Blaulicht verändert nur seinen Zustand; nicht das
                            // gesamte Cockpitpanel erneut durchlaufen.
                            entry.BlueLastKnown = (currentMask & entry.BlueMask) != 0;
                            FCSetCockpitSprite(entry, "Blaulicht", entry.BlueLastKnown);
                        }
                    }
                }
                if (now >= entry.NextCockpitSync)
                {
                    entry.NextCockpitSync = now + 0.50f;
                    FCSyncCockpitSprites(entry);
                }
                // Kein GetComponentsInChildren und keine Reflection-Typsuche
                // mehr im wiederkehrenden Check. Die Matrixbuttons wurden beim
                // Aufbau einmal erfasst; der Harmony-Postfix reagiert zudem auf
                // echte native Zustandsaenderungen.
                if (now >= entry.MatrixNextInteractionCheck)
                {
                    // Nur EIN gezielter Reparaturdurchlauf nach dem Maskenwechsel.
                    // Im Normalzustand seltener pruefen; OnBeginUse und Harmony bleiben aktiv.
                    entry.MatrixNextInteractionCheck = now + 6.0f;
                    foreach (Component button in entry.MatrixRegisteredButtons)
                        if (button != null) FCEnsureMatrixButtonInteraction(button);
                }
            }
            catch (Exception ex)
            {
                // Fehler nur protokollieren, niemals Blaulicht oder Cockpitsteuerung blockieren.
                UnityEngine.Debug.LogWarning("[FireControl MATRIX] Interaktions-Reparatur: " + ex.Message);
            }
        }

        private void FCUpdateRealPolice()
        {
            // Der originale Controller schaltet die registrierten CarLightCurve-Komponenten.
            FCScanRealPolice();
            for (int i = fcRealPolice.Count - 1; i >= 0; i--)
            {
                if (fcRealPolice[i].Root == null || fcRealPolice[i].Controller == null)
                    fcRealPolice.RemoveAt(i);
                else
                    FCUpdatePoliceMatrix(fcRealPolice[i]);
            }
        }

        private void FCRemoveRealPolice()
        {
            FCCleanupEquipment();
            foreach (FCRealPoliceFlash entry in fcRealPolice)
            {
                if (entry.Controller != null)
                {
                    FieldInfo? f = FCNativeField(entry.Controller.GetType(), "carLights");
                    System.Collections.IDictionary? table = f?.GetValue(entry.Controller) as System.Collections.IDictionary;
                    if (table != null)
                        foreach (var pair in entry.NativeOriginalGroups) table[pair.Key] = pair.Value;
                }
                foreach (GameObject node in entry.NativeObjects) if (node != null) Destroy(node);
                foreach (GameObject addon in entry.Addons) if (addon != null) Destroy(addon);
                foreach (Component component in entry.AddedComponents) if (component != null) Destroy(component);
            }
            foreach (FCVisualBackup backup in fcVisualBackups)
            {
                if (backup.Filter != null) backup.Filter.sharedMesh = backup.Mesh;
                if (backup.Renderer != null)
                {
                    if (backup.Materials != null) backup.Renderer.sharedMaterials = backup.Materials;
                    backup.Renderer.enabled = backup.RendererEnabled;
                }
            }
            fcVisualBackups.Clear();
            foreach (FCRealPoliceFlash entry in fcRealPolice)
                if (entry.MatrixPanel != null)
                    foreach (Component button in entry.MatrixPanel.GetComponentsInChildren(
                        AccessTools.TypeByName("LocalPanel.MatrixButton") ?? typeof(Transform), true))
                    {
                        fcMatrixButtons.Remove(button);
                        fcMatrixButtonEntries.Remove(button);
                        fcCockpitButtonKinds.Remove(button);
                    }
            fcRealPolice.Clear();
            fcPendingControllers.Clear();
            fcPendingIds.Clear();
            fcProcessedPoliceIds.Clear();
            fcInitialDiscoveryDone = false;
            fcAutoPendingControllers.Clear();
            fcAutoSeenIds.Clear();
            fcAutoInstalled.Clear();
            if (ReferenceEquals(fcSpawnOwner, this)) fcSpawnOwner = null;
        }




        // F9: einmaliger, nur lesender Diagnoseexport der ORIGINALEN GameDatabase-Items.
        // Keine Prefab-Instanziierung, keine Manipulation an Fahrzeugen oder Inventaren.


        private static string FCItemRelativePath(Transform root, Transform current)
        {
            if (current == root) return ".";
            var names = new List<string>();
            while (current != null && current != root)
            {
                names.Add(current.name);
                current = current.parent;
            }
            names.Reverse();
            return string.Join("/", names.ToArray());
        }


        // F11: nicht-invasive Nachverfolgung der originalen Q->Pickup-Aufrufkette.
        private Harmony? fcPickupTraceHarmony;
        private static ModMenu? fcPickupTraceInstance;








        // Nur das von Fire Control erzeugte Original-Item im POL_FC pruefen.
        // Der native Gate.IsOpen-Status wird nach Ende der Oeffnungsanimation gesetzt.
        private void FCInstallPickupTrace()
        {
            fcPickupTraceInstance = this;
            try
            {
                fcPickupTraceHarmony = new Harmony("de.notruf112.firecontrol.pickup-native");
                Type focus = AccessTools.TypeByName("com.crenetic.Notruf2019.Interact.InteractionFocus");
                Type avatar = AccessTools.TypeByName("com.crenetic.N2019Plugins.Character.Avatar");
                MethodInfo canPickup = focus != null ? AccessTools.Method(focus, "CanPickup") : null;
                if (canPickup != null)
                    fcPickupTraceHarmony.Patch(canPickup, postfix: new HarmonyMethod(typeof(ModMenu), nameof(FCGateCanPickup)));
                if (avatar != null)
                    foreach (MethodInfo method in avatar.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (method.Name != "Pickup") continue;
                        ParameterInfo[] pars = method.GetParameters();
                        if (pars.Length == 0 || !typeof(Item).IsAssignableFrom(pars[0].ParameterType)) continue;
                        fcPickupTraceHarmony.Patch(method,
                            prefix: new HarmonyMethod(typeof(ModMenu), nameof(FCGateAvatarPickup)),
                            postfix: new HarmonyMethod(typeof(ModMenu), nameof(FCTraceAvatarPickupAfter)));
                    }
            }
            catch { }
        }

        // Alle von Fire Control nachgeruesteten Ausruestungsgegenstaende
        // gehoeren zur gleichen nativen Kofferraum-Interaktionsregel.
        private static bool FCExtinguisherTrunkOpen(Item item)
        {
            ModMenu mod = fcPickupTraceInstance;
            if (mod == null || item == null) return true;
            FCEquipmentRecord record = null;
            foreach (FCEquipmentRecord candidate in mod.fcEquipmentRecords.Values)
            {
                if (candidate.Item != null && candidate.Item == item)
                {
                    record = candidate;
                    break;
                }
            }
            if (record == null || record.Car == null) return true; // Fremde Items unveraendert.
            Transform door = record.Car.Find("Visuals/Door_B");
            if (door == null) { mod.FCLogMissingTrunkGate(record.Car, "Door_B fehlt"); return false; }
            Component gate = door.GetComponent("Gate");
            if (gate == null) { mod.FCLogMissingTrunkGate(record.Car, "Gate fehlt"); return false; }
            object open = FCReadMemberSilent(gate, "IsOpen");
            if (!(open is bool)) { mod.FCLogMissingTrunkGate(record.Car, "Gate.IsOpen unlesbar"); return false; }
            return (bool)open;
        }
        private readonly HashSet<int> fcMissingTrunkGateLogged = new HashSet<int>();
        private void FCLogMissingTrunkGate(Transform car, string reason)
        {
            if (fcMissingTrunkGateLogged.Add(car.GetInstanceID()))
                { } // logging disabled
        }
        // Sperrt die native Fokus-Aktion und damit die Q-Aufnahme bei geschlossener Klappe.
        private static void FCGateCanPickup(object __instance, object[] __args, ref bool __result)
        {
            Item item = null;
            if (__args != null) foreach (object a in __args) if (a is Item) { item = (Item)a; break; }
            if (item != null && !FCExtinguisherTrunkOpen(item)) __result = false;
        }
        // Zweite Sicherung: auch direkte Avatar.Pickup-Aufrufe duerfen nicht umgehen.
        private static bool FCGateAvatarPickup(object __instance, object[] __args)
        {
            Item item = __args != null && __args.Length > 0 ? __args[0] as Item : null;
            if (item != null && !FCExtinguisherTrunkOpen(item)) return false;
            return true;
        }



        // F13: protokolliert echte GOAP-Entscheidungen, ohne Spielentscheidungen zu ueberschreiben.




        // F12: originalen Aufruf beobachten, ohne den Pickup selbst zu veraendern.
        private static void FCTraceAvatarPickupAfter(object __instance, object[] __args)
        {
            if (fcPickupTraceInstance == null) return;
            Item item = __args != null && __args.Length > 0 ? __args[0] as Item : null;
            if (item == null) return;
            // Nur native Items, die Fire Control am Polizeifahrzeug eingebaut hat.
            bool ours = false;
            foreach (FCEquipmentRecord record in fcPickupTraceInstance.fcEquipmentRecords.Values)
                if (record.Item != null && record.Item == item) { ours = true; break; }
            if (!ours) return;
            fcPickupTraceInstance.StartCoroutine(fcPickupTraceInstance.FCNativePickupFallback(item, __instance));
        }

        // Native Item-Sequenz als eng begrenzter Fallback, wenn Avatar.Pickup
        // den Item-Zustand nicht veraendert. Kein eigener Ausruestungszustand.
        private readonly HashSet<int> fcPickupFallbackRunning = new HashSet<int>();
        private IEnumerator FCNativePickupFallback(Item item, object avatar)
        {
            if (item == null || !FCExtinguisherTrunkOpen(item)) yield break;
            int id = item.GetInstanceID();
            if (!fcPickupFallbackRunning.Add(id)) yield break;
            yield return new WaitForSeconds(0.35f);
            try
            {
                if (item == null || !FCExtinguisherTrunkOpen(item) || item.Owner != null || FCReadMemberSilent(item, "nextOwner") != null) yield break;
                IItemOwner owner = avatar as IItemOwner;
                if (owner == null)
                {
                    { } // logging disabled
                    yield break;
                }
                if (!item.CanPickup(true) || item.IsAttachedToStatic())
                {
                    { } // logging disabled
                    yield break;
                }
                { } // logging disabled
                yield return StartCoroutine(item.PickupSequence(owner, null));
                { } // logging disabled
            }
            finally { fcPickupFallbackRunning.Remove(id); }
        }



        private static object FCReadMemberSilent(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                for (Type t = obj.GetType(); t != null; t = t.BaseType)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    PropertyInfo p = t.GetProperty(name, flags);
                    if (p != null) return p.GetValue(obj, null);
                    FieldInfo f = t.GetField(name, flags);
                    if (f != null) return f.GetValue(obj);
                }
            }
            catch (Exception ex) { return "ERR:" + ex.GetType().Name; }
            return "UNAVAILABLE";
        }



        // ORIGINAL-AUSRUESTUNG: eine einheitliche native Item.Storage-Pipeline.
        // Kein Inventar-Nachbau, keine kuenstlichen Hold-/Use-Animationen.
        private sealed class FCEquipmentSpec
        {
            public readonly string Key;
            public readonly string[] PrefabNames;
            public readonly string[] VisualNames;
            public readonly int Ordinal;

            public FCEquipmentSpec(string key, int ordinal, string[] prefabs, params string[] visuals)
            {
                Key = key;
                Ordinal = ordinal;
                PrefabNames = prefabs;
                VisualNames = visuals;
            }
        }

        private sealed class FCEquipmentRecord
        {
            public Transform Car;
            public Transform Anchor;
            public Item Item;
            public GameObject ItemObject;
            public Renderer[] DecorativeRenderers;
            public bool[] DecorativeStates;
            public bool WasHeld;
            public GameObject PrefabVisual;
            public Renderer[] NativeRenderers;
            public bool[] NativeRendererStates;
            public bool IsShowingPrefab;
            // Die native GameDatabase-Groesse ist unabhaengig von der
            // verkleinerten Fahrzeug-Dekoration und deren Parent-Scale.
            public Vector3 NativeWorldScale;
            // Unveraenderte lokale Originalskalierung aus der GameDatabase.
            // Beim Tragen darf niemals die Welt-Skalierung des Fahrzeugankers gelten.
            public Vector3 NativeLocalScale;
            public bool TriopanDropObserved;
            public bool WasCarriedLastFrame;
            public GameObject NativeHighlightRoot;
            public MeshFilter[] NativeHighlightMeshes;
            public Matrix4x4[] NativeHighlightTransforms;
        }

        // Ordinal ist die Reihenfolge der passenden dekorativen Einzelobjekte
        // in der Fahrzeughierarchie (nicht die Zahl im GameDatabase-Prefabnamen).
        private static readonly FCEquipmentSpec[] fcEquipmentSpecs =
        {
            new FCEquipmentSpec("Pulverloescher_0", 0,
                new[] { "Pulver_Feuerloescher", "Pulverfeuerloescher", "Feuerloescher_Pulver" },
                "feuerloescher_pulver", "pulverfeuerloescher"),
            new FCEquipmentSpec("Pulverloescher_1", 1,
                new[] { "Pulver_Feuerloescher", "Pulverfeuerloescher", "Feuerloescher_Pulver" },
                "feuerloescher_pulver", "pulverfeuerloescher"),
            new FCEquipmentSpec("Pulverloescher_2", 2,
                new[] { "Pulver_Feuerloescher", "Pulverfeuerloescher", "Feuerloescher_Pulver" },
                "feuerloescher_pulver", "pulverfeuerloescher"),
            new FCEquipmentSpec("Warnblitzleuchte", 0,
                new[] { "Weitwarnblitzleuchte", "Warnblitzleuchte", "Weitwarnleuchte", "Blitzleuchte" },
                "weitwarnblitz", "warnblitzleuchte", "weitwarnleuchte", "blitzleuchte"),
            new FCEquipmentSpec("Akkuschrauber", 0,
                new[] { "Akkuschrauber", "Akku_Schrauber", "Akkubohrer", "Bohrschrauber" },
                "akkuschrauber", "akkubohrer", "bohrschrauber"),
            new FCEquipmentSpec("Besen", 0,
                new[] { "Besen", "Strassenbesen", "Handbesen" },
                "besen", "strassenbesen"),
            new FCEquipmentSpec("Bremsblock_1", 0,
                new[] { "Bremsblock", "Bremsklotz", "Unterlegkeil", "Radkeil" },
                "bremsblock", "bremsbloecke", "bremsklotz", "unterlegkeil", "radkeil"),
            new FCEquipmentSpec("Bremsblock_2", 1,
                new[] { "Bremsblock", "Bremsklotz", "Unterlegkeil", "Radkeil" },
                "bremsblock", "bremsbloecke", "bremsklotz", "unterlegkeil", "radkeil"),
            new FCEquipmentSpec("Bremsblock_3", 2,
                new[] { "Bremsblock", "Bremsklotz", "Unterlegkeil", "Radkeil" },
                "bremsblock", "bremsbloecke", "bremsklotz", "unterlegkeil", "radkeil"),
            new FCEquipmentSpec("Bremsblock_4", 3,
                new[] { "Bremsblock", "Bremsklotz", "Unterlegkeil", "Radkeil" },
                "bremsblock", "bremsbloecke", "bremsklotz", "unterlegkeil", "radkeil"),
            new FCEquipmentSpec("Taschenlampe_1", 0,
                new[] { "Taschenlampe", "Handlampe" },
                "taschenlampe"),
            new FCEquipmentSpec("Seitenschneider", 0,
                new[] { "Seitenschneider" },
                "seitenschneider"),
            new FCEquipmentSpec("Triopan", 0,
                new[] { "Triopan", "Faltsignal", "Warndreieck" },
                "triopan", "faltsignal", "warndreieck"),
            new FCEquipmentSpec("CO2_Feuerloescher", 0,
                new[] { "CO2_Feuerloescher", "Feuerloescher_CO2", "Kohlendioxid_Feuerloescher" },
                "feuerloescher_co2", "co2_feuerloescher", "kohlendioxidloescher")
        };

        private readonly Dictionary<string, FCEquipmentRecord> fcEquipmentRecords =
            new Dictionary<string, FCEquipmentRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> fcEquipmentFailures =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> fcEquipmentUnresolvedLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Item> fcEquipmentPrefabCache = new List<Item>();
        private GameDatabase fcEquipmentLastDatabase;
        private float fcExtinguisherNextScan;
        private const float FC_EXT_RETURN_RADIUS = 0.85f;

        private static string FCEquipmentNormalize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            StringBuilder sb = new StringBuilder(value.Length);
            foreach (char ch in value.ToLowerInvariant())
            {
                switch (ch)
                {
                    case 'ä': sb.Append("ae"); break;
                    case 'ö': sb.Append("oe"); break;
                    case 'ü': sb.Append("ue"); break;
                    case 'ß': sb.Append("ss"); break;
                    default: if (char.IsLetterOrDigit(ch)) sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }

        private void FCEquipmentRefreshPrefabs(GameDatabase db)
        {
            if (db == null) return;
            if (fcEquipmentLastDatabase == db && fcEquipmentPrefabCache.Count > 0) return;
            fcEquipmentPrefabCache.Clear();
            fcEquipmentLastDatabase = db;
            // itemCache ist die originäre Item-Prefabliste der GameDatabase.
            FieldInfo itemField = AccessTools.Field(db.GetType(), "itemCache");
            System.Collections.IEnumerable items = itemField == null ? null :
                itemField.GetValue(db) as System.Collections.IEnumerable;
            if (items == null) return;
            foreach (object entry in items)
            {
                Item item = entry as Item;
                if (item != null) fcEquipmentPrefabCache.Add(item);
            }
            if (fcEquipmentPrefabCache.Count > 0)
                Debug.Log("[FC EQUIPMENT] Native Datenbank-Items geladen: " + fcEquipmentPrefabCache.Count);
        }

        private Item FCEquipmentFindPrefab(FCEquipmentSpec spec)
        {
            Item result = null;
            int best = 0;
            foreach (Item candidate in fcEquipmentPrefabCache)
            {
                if (candidate == null) continue;
                string normalized = FCEquipmentNormalize(candidate.name);
                for (int i = 0; i < spec.PrefabNames.Length; i++)
                {
                    string wanted = FCEquipmentNormalize(spec.PrefabNames[i]);
                    int score = normalized == wanted ? 100 :
                        (wanted.Length >= 6 && normalized.Contains(wanted) ? 75 - Math.Min(20, normalized.Length - wanted.Length) : 0);
                    if (score > best) { best = score; result = candidate; }
                }
            }
            return result;
        }

        private Transform FCEquipmentFindDecoration(Transform car, FCEquipmentSpec spec)
        {
            // Nur Einzelmeshes, niemals ganze Gerätegruppen oder Fahrzeugbauteile
            // verstecken. Die Reihenfolge ist innerhalb einer Fahrzeuginstanz stabil.
            Transform visualRoot = car.Find("Visuals");
            if (visualRoot == null) return null;
            List<Transform> matches = new List<Transform>();
            foreach (Transform t in visualRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == visualRoot) continue;
                if (t.GetComponentInParent<Item>() != null) continue;
                if (t.GetComponentInChildren<Renderer>(true) == null) continue;
                string name = FCEquipmentNormalize(t.name);
                for (int a = 0; a < spec.VisualNames.Length; a++)
                {
                    string alias = FCEquipmentNormalize(spec.VisualNames[a]);
                    if (alias.Length >= 5 && name.Contains(alias))
                    {
                        matches.Add(t);
                        break;
                    }
                }
            }
            // Bevorzugt die obersten passenden Objektwurzeln. Untermeshes
            // derselben Deko duerfen nicht versehentlich doppelt zaehlen.
            matches.RemoveAll(t =>
            {
                Transform parent = t.parent;
                while (parent != null && parent != visualRoot)
                {
                    if (matches.Contains(parent)) return true;
                    parent = parent.parent;
                }
                return false;
            });
            matches.Sort((a, b) => string.CompareOrdinal(FCEquipmentPath(visualRoot, a), FCEquipmentPath(visualRoot, b)));
            if (spec.Key.StartsWith("Bremsblock_", StringComparison.Ordinal) && matches.Count == 1)
            {
                Renderer[] groupRenderers = matches[0].GetComponentsInChildren<Renderer>(true);
                if (groupRenderers.Length >= 4)
                {
                    List<Transform> individual = new List<Transform>();
                    foreach (Renderer r in groupRenderers)
                        if (r != null && r.transform != matches[0]) individual.Add(r.transform);
                    individual.Sort((a, b) => string.CompareOrdinal(FCEquipmentPath(visualRoot, a), FCEquipmentPath(visualRoot, b)));
                    if (individual.Count >= 4 && spec.Ordinal < individual.Count)
                        return individual[spec.Ordinal];
                }
            }
            return spec.Ordinal < matches.Count ? matches[spec.Ordinal] : null;
        }

        private static string FCEquipmentPath(Transform root, Transform t)
        {
            // Sibling-Indizes machen gleichnamige Duplikate eindeutig und stabil.
            List<string> parts = new List<string>();
            while (t != null && t != root)
            {
                parts.Add(t.GetSiblingIndex().ToString("D4"));
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        // Haupt-Update-Signatur beibehalten: Main.cs muss NICHT angefasst werden.
        private void FCInstallOriginalExtinguisher()
        {
            // WICHTIG: Dieser Einstieg wird aus Main.Update aufgerufen. Die
            // Zustandspflege muss in JEDEM Frame laufen, nicht nur alle 6 Sekunden.
            // In den vorherigen Versionen wurde sie ueberhaupt nicht aufgerufen:
            // deswegen blieben Itemgroesse und Triopan-Zustand unveraendert.
            FCUpdateExtinguisherWorldAnchors();
            if (Time.unscaledTime < fcExtinguisherNextScan) return;
            fcExtinguisherNextScan = Time.unscaledTime + 6f;
            GameDatabase db = GameDatabase.Instance;
            if (db == null || fcRealPolice.Count == 0) return;
            FCEquipmentRefreshPrefabs(db);
            if (fcEquipmentPrefabCache.Count == 0) return;

            foreach (FCRealPoliceFlash vehicle in fcRealPolice)
            {
                Transform car = vehicle.Root;
                if (car == null || !car.gameObject.scene.IsValid()) continue;
                int carId = car.GetInstanceID();
                foreach (FCEquipmentSpec spec in fcEquipmentSpecs)
                {
                    string key = carId + ":" + spec.Key;
                    FCEquipmentRecord existing;
                    if (fcEquipmentRecords.TryGetValue(key, out existing) &&
                        existing != null && existing.Item != null) continue;
                    if (fcEquipmentFailures.Contains(key)) continue;
                    Transform visual = FCEquipmentFindDecoration(car, spec);
                    if (visual == null) continue; // Dieses Fahrzeug besitzt das Teil nicht.
                    Item prefab = FCEquipmentFindPrefab(spec);
                    if (prefab == null)
                    {
                        if (fcEquipmentUnresolvedLogged.Add(spec.Key))
                            Debug.LogWarning("[FC EQUIPMENT] Kein natives Item-Prefab fuer " + spec.Key +
                                ". Deko bleibt sichtbar; keine Attrappe erzeugt.");
                        continue;
                    }
                    FCEquipmentCreate(car, spec, key, visual, prefab);
                }
            }
        }

        // Richtet die native Item-Instanz nach dem dekorativen Fahrzeug-Prefab aus.
        // Die Item-/Storage-Logik und die Original-Pickup-Animation bleiben erhalten.
        // Renderer-Bounds erlauben eine korrekte Groessenanpassung auch wenn die
        // Deko und das Item verschiedene Root-Scales bzw. Zwischen-Parents haben.
        private static void FCEquipmentMatchDecoration(Transform itemRoot, Transform decoration, string equipmentKey)
        {
            if (itemRoot == null || decoration == null) return;
            itemRoot.position = decoration.position;
            itemRoot.rotation = decoration.rotation;

            // Renderer-Ausrichtung beruecksichtigen: einige Native-Items (z.B.
            // Besen) haben einen anders rotierten Mesh-Child als die Fahrzeugdeko.
            Renderer targetRenderer = FCEquipmentPrimaryRenderer(decoration);
            Renderer itemRenderer = FCEquipmentPrimaryRenderer(itemRoot);
            if (targetRenderer != null && itemRenderer != null)
            {
                Quaternion correction = targetRenderer.transform.rotation *
                    Quaternion.Inverse(itemRenderer.transform.rotation);
                itemRoot.rotation = correction * itemRoot.rotation;
            }

            // Gewuenschte sichtbare Groesse vom tatsaechlichen Deko-Mesh uebernehmen.
            // Nicht einfach visual.localScale zuweisen: bei verschachtelten Unity-
            // Prefabs ist diese von den Scales der Parents abhaengig.
            Bounds desired = new Bounds();
            Bounds actual = new Bounds();
            // Feuerloescher, Triopan und Warnblitzleuchten besitzen im nativen
            // Item teils mehrere Renderer (z.B. Hilfs-/Effektmeshes). Deren
            // Gesamt-Bounds sind groesser als das sichtbare Geraet: ein Vergleich
            // aller Renderer skaliert das echte Item deshalb viel zu klein.
            // Nur fuer diese Gruppen den Haupt-Mesh-Renderer vergleichen.
            // Besen, Bremsbloecke und alle anderen Items bleiben unveraendert.
            bool primaryOnly = equipmentKey.StartsWith("Pulverloescher_", StringComparison.Ordinal) ||
                equipmentKey == "CO2_Feuerloescher" || equipmentKey == "Triopan" ||
                equipmentKey == "Warnblitzleuchte";
            bool measured = false;
            if (primaryOnly && targetRenderer != null && itemRenderer != null)
                measured = FCEquipmentSingleRendererBounds(targetRenderer, out desired) &&
                           FCEquipmentSingleRendererBounds(itemRenderer, out actual);
            if (!measured)
                measured = FCEquipmentRendererBounds(decoration, out desired) &&
                           FCEquipmentRendererBounds(itemRoot, out actual);
            if (measured)
            {
                float wantedSize = desired.size.magnitude;
                float actualSize = actual.size.magnitude;
                if (wantedSize > 0.0001f && actualSize > 0.0001f)
                {
                    float factor = Mathf.Clamp(wantedSize / actualSize, 0.01f, 100f);
                    itemRoot.localScale *= factor;
                    // Nach dem Skalieren erneut den GLEICHEN Messweg benutzen.
                    // Andernfalls fuehren andere Rendererkombinationen zu
                    // verschobenen Ausruestungsgegenstaenden.
                    Bounds updated = default(Bounds);
                    bool updatedOK = primaryOnly && targetRenderer != null && itemRenderer != null &&
                        FCEquipmentSingleRendererBounds(itemRenderer, out updated);
                    if (!updatedOK)
                        updatedOK = FCEquipmentRendererBounds(itemRoot, out updated);
                    if (updatedOK) itemRoot.position += desired.center - updated.center;
                    if (primaryOnly)
                        Debug.Log("[FC EQUIPMENT SIZE] " + equipmentKey +
                            " | Prefab=" + wantedSize.ToString("F3") +
                            " | Item=" + actualSize.ToString("F3") +
                            " | Faktor=" + factor.ToString("F3"));
                }
            }
        }

        private static Renderer FCEquipmentPrimaryRenderer(Transform root)
        {
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            Renderer best = null;
            float bestSize = -1f;
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null) continue;
                Bounds measured;
                if (!FCEquipmentSingleRendererBounds(renderer, out measured)) continue;
                float size = measured.size.sqrMagnitude;
                if (size > bestSize) { bestSize = size; best = renderer; }
            }
            return best;
        }

        private static bool FCEquipmentRendererBounds(Transform root, out Bounds bounds)
        {
            bounds = new Bounds();
            bool found = false;
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null) continue;
                Bounds next;
                if (!FCEquipmentSingleRendererBounds(renderer, out next)) continue;
                if (!found) { bounds = next; found = true; }
                else bounds.Encapsulate(next);
            }
            return found;
        }

        // Renderer.bounds kann bei inaktiven Prefabs leer sein. Deshalb die
        // Mesh-Grenzen direkt transformieren, bevor das Item aktiviert wird.
        private static bool FCEquipmentSingleRendererBounds(Renderer renderer, out Bounds bounds)
        {
            bounds = new Bounds();
            Bounds local;
            SkinnedMeshRenderer skinned = renderer as SkinnedMeshRenderer;
            if (skinned != null) local = skinned.localBounds;
            else
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null)
                {
                    bounds = renderer.bounds;
                    return bounds.size.sqrMagnitude > 0.00000001f;
                }
                local = filter.sharedMesh.bounds;
            }
            Vector3 min = local.min;
            Vector3 max = local.max;
            Transform t = renderer.transform;
            bool first = true;
            for (int x = 0; x < 2; x++)
                for (int y = 0; y < 2; y++)
                    for (int z = 0; z < 2; z++)
                    {
                        Vector3 point = t.TransformPoint(new Vector3(x == 0 ? min.x : max.x,
                            y == 0 ? min.y : max.y, z == 0 ? min.z : max.z));
                        if (first) { bounds = new Bounds(point, Vector3.zero); first = false; }
                        else bounds.Encapsulate(point);
                    }
            return !first;
        }

        // Bei diesen Gegenstaenden unterscheiden sich die nativen Item-Meshes und
        // die im Fahrzeug-Prefab skalierten Deko-Meshes. Ein Bounds-Faktor kann
        // deshalb niemals zuverlaessig die in Unity festgelegte Groesse liefern.
        // Stattdessen wird die sichtbare Prefab-Geometrie 1:1 (inklusive aller
        // Renderer-Transforms) an das native Item gehaengt. Das originale Item
        // behaelt Collider, Skripte, Storage, Pickup und Use unveraendert.
        private static bool FCEquipmentUseExactPrefabVisual(string equipmentKey)
        {
            return equipmentKey.StartsWith("Pulverloescher_", StringComparison.Ordinal) ||
                equipmentKey == "CO2_Feuerloescher" || equipmentKey == "Triopan" ||
                equipmentKey == "Warnblitzleuchte" || equipmentKey == "Akkuschrauber";
        }

        private static GameObject FCEquipmentCopyExactPrefabVisual(Transform itemRoot, Transform decoration, string key)
        {
            // Nur reine Mesh-Renderdaten uebernehmen, niemals die Spielskripte,
            // Interaktionen, Rigidbody-Komponenten oder Collider des Deko-Prefabs.
            // Fuer Skinned/Partikel-Meshes bleibt die bisherige Methode Fallback.
            Renderer[] renderers = decoration.GetComponentsInChildren<Renderer>(true);
            List<Renderer> nativeMeshes = new List<Renderer>();
            foreach (Renderer renderer in itemRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer is MeshRenderer || renderer is SkinnedMeshRenderer)
                    nativeMeshes.Add(renderer);
            }

            GameObject copyRoot = new GameObject("FC_OriginalPrefabVisual_" + key);
            copyRoot.transform.SetParent(itemRoot, false);
            copyRoot.transform.localPosition = Vector3.zero;
            copyRoot.transform.localRotation = Quaternion.identity;
            copyRoot.transform.localScale = Vector3.one;

            int count = 0;
            try
            {
                foreach (Renderer sourceRenderer in renderers)
                {
                    MeshRenderer source = sourceRenderer as MeshRenderer;
                    if (source == null) continue;
                    MeshFilter filter = source.GetComponent<MeshFilter>();
                    if (filter == null || filter.sharedMesh == null) continue;

                    GameObject mesh = new GameObject("FC_PrefabMesh_" + count + "_" + source.name);
                    mesh.transform.SetParent(copyRoot.transform, false);
                    // Entscheidend: die komplette Welt-Transform-Matrix des
                    // Prefab-Meshes vor dem Ausblenden der Dekoration uebernehmen.
                    Matrix4x4 local = copyRoot.transform.worldToLocalMatrix * source.transform.localToWorldMatrix;
                    Vector3 x = local.GetColumn(0);
                    Vector3 y = local.GetColumn(1);
                    Vector3 z = local.GetColumn(2);
                    float sx = x.magnitude, sy = y.magnitude, sz = z.magnitude;
                    if (sx < 0.000001f || sy < 0.000001f || sz < 0.000001f)
                    {
                        UnityEngine.Object.Destroy(mesh);
                        continue;
                    }
                    // Links-/rechtshaendige Spiegelungen bei negativen Prefab-Scales.
                    if (Vector3.Dot(Vector3.Cross(x, y), z) < 0f) sx = -sx;
                    mesh.transform.localPosition = local.GetColumn(3);
                    mesh.transform.localRotation = Quaternion.LookRotation(z / sz, y / sy);
                    mesh.transform.localScale = new Vector3(sx, sy, sz);
                    mesh.layer = source.gameObject.layer;

                    mesh.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                    MeshRenderer copied = mesh.AddComponent<MeshRenderer>();
                    copied.sharedMaterials = source.sharedMaterials;
                    copied.enabled = source.enabled;
                    copied.shadowCastingMode = source.shadowCastingMode;
                    copied.receiveShadows = source.receiveShadows;
                    count++;
                }
                if (count == 0)
                {
                    UnityEngine.Object.Destroy(copyRoot);
                    return null;
                }
                // Die originale Item-Geometrie bleibt unveraendert gespeichert.
                // Sie wird erst bei Entnahme wieder sichtbar, damit dynamische
                // Items (z.B. Triopan-Faltsignal) ihre Animationen behalten.
                Debug.Log("[FC EQUIPMENT PREFAB] " + key +
                    " | Fahrzeug-Prefab-Geometrie: " + count);
                return copyRoot;
            }
            catch (Exception ex)
            {
                UnityEngine.Object.Destroy(copyRoot);
                Debug.LogWarning("[FC EQUIPMENT PREFAB] " + key + " | Fallback: " + ex.Message);
                return null;
            }
        }

        // Das Spiel zeichnet den farbigen Umriss nicht anhand des Renderers,
        // sondern anhand der Caches in InteractiveObject<T,I>.
        // Darum beide Highlight-Caches beim Zustandswechsel synchronisieren.
        private static void FCEquipmentAssignHighlight(FCEquipmentRecord record, bool prefabLook)
        {
            if (record.Item == null) return;
            try
            {
                Type type = record.Item.GetType();
                FieldInfo rootField = AccessTools.Field(type, "highLight");
                FieldInfo meshField = AccessTools.Field(type, "highlightMeshes");
                FieldInfo matrixField = AccessTools.Field(type, "highlightTransform");
                if (meshField == null || matrixField == null) return;
                if (!prefabLook)
                {
                    if (rootField != null) rootField.SetValue(record.Item, record.NativeHighlightRoot);
                    meshField.SetValue(record.Item, record.NativeHighlightMeshes);
                    matrixField.SetValue(record.Item, record.NativeHighlightTransforms);
                    return;
                }
                if (record.PrefabVisual == null) return;
                MeshFilter[] meshes = record.PrefabVisual.GetComponentsInChildren<MeshFilter>(true);
                if (meshes.Length == 0) return;
                List<MeshFilter> valid = new List<MeshFilter>();
                foreach (MeshFilter mesh in meshes)
                    if (mesh != null && mesh.sharedMesh != null) valid.Add(mesh);
                Matrix4x4[] matrices = new Matrix4x4[valid.Count];
                for (int i = 0; i < valid.Count; i++)
                    matrices[i] = record.Item.transform.worldToLocalMatrix * valid[i].transform.localToWorldMatrix;
                if (rootField != null) rootField.SetValue(record.Item, record.PrefabVisual);
                meshField.SetValue(record.Item, valid.ToArray());
                matrixField.SetValue(record.Item, matrices);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[FC EQUIPMENT] Highlight-Cache: " + ex.Message);
            }
        }

        private static void FCEquipmentSetPrefabAppearance(FCEquipmentRecord record, bool prefabLook)
        {
            if (record.PrefabVisual == null || record.IsShowingPrefab == prefabLook) return;
            record.IsShowingPrefab = prefabLook;
            // Erst aktivieren/deaktivieren, dann den passenden Highlight-Cache setzen.
            record.PrefabVisual.SetActive(prefabLook);
            if (record.NativeRenderers != null)
                for (int i = 0; i < record.NativeRenderers.Length; ++i)
                    if (record.NativeRenderers[i] != null)
                        record.NativeRenderers[i].enabled = !prefabLook && record.NativeRendererStates[i];
            FCEquipmentAssignHighlight(record, prefabLook);
        }

        // Die sichtbare Fahrzeugdeko und das native Item besitzen absichtlich
        // unterschiedliche Groessen. Bei Unitys SetParent(..., true) wird die
        // bisherige Weltgroesse konserviert. Deshalb die GameDatabase-Groesse
        // vor dem ersten Aufnehmen und nach jedem Elternwechsel sicherstellen.
        // Keine Meshes, Pivot-Punkte oder Animationen werden hier skaliert.
        private static Vector3 FCEquipmentOriginalWorldScale(Item prefab)
        {
            Vector3 scale = prefab.transform.lossyScale;
            if (Mathf.Abs(scale.x) < 0.00001f ||
                Mathf.Abs(scale.y) < 0.00001f ||
                Mathf.Abs(scale.z) < 0.00001f)
                scale = prefab.transform.localScale;
            return scale;
        }

        // Native GameDatabase-Skalierung nach Entnahme oder Ablegen herstellen.
        // Die fruehere Weltmassstabs-Berechnung verkleinerte einzelne Originalitems
        // beim Uebergang von Fahrzeug-Storage zum Avatar erneut.
        private static void FCEquipmentRestoreNativeLocalScale(Transform item, Vector3 nativeWorldScale)
        {
            if (item == null) return;
            // Item.OnItemExchange nutzt SetParent(parent, true). Der Avatar und
            // der Fahrzeuganker haben ggf. andere Parent-Skalierungen. Darum
            // die echte GameDatabase-Weltgroesse statt ihrer lokalen Skalierung
            // unter dem jeweils neuen Parent wiederherstellen.
            Vector3 parentScale = item.parent == null ? Vector3.one : item.parent.lossyScale;
            Vector3 desired = new Vector3(
                Mathf.Abs(parentScale.x) > 0.00001f ? nativeWorldScale.x / parentScale.x : item.localScale.x,
                Mathf.Abs(parentScale.y) > 0.00001f ? nativeWorldScale.y / parentScale.y : item.localScale.y,
                Mathf.Abs(parentScale.z) > 0.00001f ? nativeWorldScale.z / parentScale.z : item.localScale.z);
            if ((item.localScale - desired).sqrMagnitude > 0.00000001f)
                item.localScale = desired;
        }

        // PlaceableItem hat eigene Stored/Carried/PlacedConnection-Visual-Sets.
        // Ein Triopan ist nur dann wirklich ausgeklappt, wenn PlacedConnection aktiv ist.
        // Die Pruefung greift genau EINMAL nach dem nativen Drop, nicht jedes Frame.
        private static void FCEquipmentEnsureTriopanOpened(FCEquipmentRecord record)
        {
            if (!(record.Item is PlaceableItem triopan) || triopan.IsStored || triopan.Owner != null)
                return;
            try
            {
                Type type = triopan.GetType();
                FieldInfo onlyField = FCEquipmentInheritedField(type, "placedOnConnectOnly");
                if (onlyField != null && onlyField.FieldType == typeof(bool))
                    onlyField.SetValue(triopan, false);

                FieldInfo stateField = FCEquipmentInheritedField(type, "internalState");
                MethodInfo apply = FCEquipmentInheritedMethod(type, "AssignInternalState");
                if (stateField == null || apply == null || !stateField.FieldType.IsEnum)
                {
                    Debug.LogWarning("[FC EQUIPMENT TRIOPAN] Originales PlaceableItem besitzt keine auslesbare PlacedConnection-Umschaltung.");
                    return;
                }
                object target = Enum.Parse(stateField.FieldType, "PlacedConnection");
                if (!Equals(stateField.GetValue(triopan), target))
                {
                    stateField.SetValue(triopan, target);
                    apply.Invoke(triopan, new object[] { target });
                    Debug.Log("[FC EQUIPMENT TRIOPAN] Ausgeklappte Original-Visuals nach Bodenablage aktiviert.");
                }
                else
                {
                    // Der Spielzustand ist bereits richtig. Nicht in die native
                    // Visual-Logik eingreifen; nur den Zustand einmal protokollieren.
                    Debug.Log("[FC EQUIPMENT TRIOPAN] Native PlacedConnection bereits aktiv.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[FC EQUIPMENT TRIOPAN] Originale Aufstell-Visuals: " + ex);
            }
        }

        private static FieldInfo FCEquipmentInheritedField(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                FieldInfo found = t.GetField(name, BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (found != null) return found;
            }
            return null;
        }

        private static MethodInfo FCEquipmentInheritedMethod(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                MethodInfo found = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (found != null) return found;
            }
            return null;
        }

        private void FCEquipmentCreate(Transform car, FCEquipmentSpec spec, string key, Transform visual, Item prefab)
        {
            GameObject slot = null;
            GameObject clone = null;
            Renderer[] decorative = visual.GetComponentsInChildren<Renderer>(true);
            bool[] oldStates = new bool[decorative.Length];
            for (int i = 0; i < decorative.Length; i++) oldStates[i] = decorative[i].enabled;
            try
            {
                slot = new GameObject("FC_EquipmentStorage_" + spec.Key);
                slot.SetActive(false);
                slot.transform.SetParent(car, false);
                slot.transform.position = visual.position;
                slot.transform.rotation = visual.rotation;

                // Wie beim getesteten Pulverloescher: Item erst an sein Lager
                // haengen und dann einschalten, damit Item.Awake Storage setzt.
                clone = UnityEngine.Object.Instantiate(prefab.gameObject);
                clone.name = prefab.name;
                clone.SetActive(false);
                clone.transform.SetParent(slot.transform, false);
                clone.transform.localPosition = Vector3.zero;
                clone.transform.localRotation = Quaternion.identity;
                clone.transform.localScale = prefab.transform.localScale;
                // Auch bei skalierten Fahrzeug-Parents die ORIGINALE native
                // Item-Weltgroesse erhalten. Die kleine Lageroptik kommt allein
                // aus FC_OriginalPrefabVisual und beeinflusst das Item nicht.
                Vector3 nativeWorldScale = FCEquipmentOriginalWorldScale(prefab);
                Vector3 nativeLocalScale = prefab.transform.localScale;
                // Im Storage die Weltposition fuer das korrekte Prefab-Mesh
                // vorbereiten. Die lokale GameDatabase-Skalierung bleibt separat
                // gespeichert und wird beim Aufheben wiederhergestellt.
                if (FCEquipmentUseExactPrefabVisual(spec.Key))
                    clone.transform.localScale = nativeLocalScale;
                // Fuer die problematischen Gegenstaende die sichtbare Geometrie
                // direkt aus der Fahrzeug-Prefab-Vorlage uebernehmen. Keine
                // Bounds-Skalierung, die Feuerloescher oder Schrauber verkleinert.
                // Besen und Bremsbloecke behalten ihren bereits funktionierenden Weg.
                Renderer[] nativeRenderers = clone.GetComponentsInChildren<Renderer>(true);
                bool[] nativeStates = new bool[nativeRenderers.Length];
                for (int i = 0; i < nativeRenderers.Length; i++)
                    nativeStates[i] = nativeRenderers[i].enabled;
                GameObject prefabVisual = null;
                if (FCEquipmentUseExactPrefabVisual(spec.Key))
                {
                    clone.transform.position = visual.position;
                    clone.transform.rotation = visual.rotation;
                    prefabVisual = FCEquipmentCopyExactPrefabVisual(clone.transform, visual, spec.Key);
                }
                if (prefabVisual == null)
                    FCEquipmentMatchDecoration(clone.transform, visual, spec.Key);
                Item item = clone.GetComponent<Item>();
                if (item == null) throw new InvalidOperationException("Native Item-Komponente fehlt");
                if (spec.Key == "Triopan" && item is PlaceableItem)
                {
                    // Der native PlaceableItem-Code aktiviert seine ausgeklappte
                    // placed_component-Darstellung bei einfacher Bodenablage nur,
                    // wenn placedOnConnectOnly=false ist. Originale Component-
                    // Animation / Visual-Sets bleiben ansonsten unangetastet.
                    FieldInfo placedOnly = FCEquipmentInheritedField(item.GetType(), "placedOnConnectOnly");
                    if (placedOnly != null) placedOnly.SetValue(item, false);
                }
                FieldInfo worldField = AccessTools.Field(item.GetType(), "isWorldItem");
                if (worldField == null) throw new InvalidOperationException("Item.isWorldItem fehlt");
                worldField.SetValue(item, false);
                slot.SetActive(true);
                clone.SetActive(true);
                if (item.Storage != slot.transform)
                    throw new InvalidOperationException("Item.Storage konnte nicht initialisiert werden");

                FCEquipmentRecord record = new FCEquipmentRecord
                {
                    Car = car, Anchor = slot.transform, Item = item,
                    ItemObject = clone, DecorativeRenderers = decorative,
                    DecorativeStates = oldStates, PrefabVisual = prefabVisual,
                    NativeRenderers = nativeRenderers, NativeRendererStates = nativeStates,
                    NativeWorldScale = nativeWorldScale,
                    NativeLocalScale = nativeLocalScale
                };
                // Originalzustand der Item-Highlightdaten nach Awake sichern.
                FieldInfo highRoot = AccessTools.Field(item.GetType(), "highLight");
                FieldInfo highMeshes = AccessTools.Field(item.GetType(), "highlightMeshes");
                FieldInfo highTransforms = AccessTools.Field(item.GetType(), "highlightTransform");
                record.NativeHighlightRoot = highRoot == null ? null : highRoot.GetValue(item) as GameObject;
                record.NativeHighlightMeshes = highMeshes == null ? null : highMeshes.GetValue(item) as MeshFilter[];
                record.NativeHighlightTransforms = highTransforms == null ? null : highTransforms.GetValue(item) as Matrix4x4[];
                // Wenn Item.Awake die bereits kopierten Dekorationsmeshes gesehen
                // hat, darf der native Highlight-Cache nicht auf diese zeigen.
                bool highlightUsesCopy = false;
                if (record.NativeHighlightMeshes != null && prefabVisual != null)
                    foreach (MeshFilter f in record.NativeHighlightMeshes)
                        if (f != null && f.transform.IsChildOf(prefabVisual.transform))
                            { highlightUsesCopy = true; break; }
                if (highlightUsesCopy || record.NativeHighlightMeshes == null ||
                    record.NativeHighlightTransforms == null ||
                    record.NativeHighlightMeshes.Length != record.NativeHighlightTransforms.Length)
                {
                    List<MeshFilter> ownMeshes = new List<MeshFilter>();
                    foreach (Renderer native in nativeRenderers)
                    {
                        if (native == null) continue;
                        MeshFilter filter = native.GetComponent<MeshFilter>();
                        if (filter != null && filter.sharedMesh != null) ownMeshes.Add(filter);
                    }
                    record.NativeHighlightRoot = clone;
                    record.NativeHighlightMeshes = ownMeshes.ToArray();
                    record.NativeHighlightTransforms = new Matrix4x4[ownMeshes.Count];
                    for (int i = 0; i < ownMeshes.Count; ++i)
                        record.NativeHighlightTransforms[i] = item.transform.worldToLocalMatrix *
                            ownMeshes[i].transform.localToWorldMatrix;
                }
                if (prefabVisual != null)
                {
                    // Im Kofferraum die exakte Prefab-Geometrie + ihren Umriss.
                    record.IsShowingPrefab = false;
                    FCEquipmentSetPrefabAppearance(record, true);
                }
                fcEquipmentRecords[key] = record;
                if (spec.Key == "Triopan")
                    Debug.Log("[FC EQUIPMENT TRIOPAN] Datenbank-Prefab=" + prefab.name +
                        " | Itemklasse=" + item.GetType().FullName +
                        " | PlaceableItem=" + (item is PlaceableItem));
                // Originale GameDatabase-Instanz-Benachrichtigung aufrufen.
                Delegate callback = GameDatabase.OnObjectInstantiated;
                if (callback != null) callback.DynamicInvoke(new object[] { clone });
                foreach (Renderer renderer in decorative) if (renderer != null) renderer.enabled = false;
                Debug.Log("[FC EQUIPMENT] Registriert: " + spec.Key + " <- " + prefab.name + " @ " + car.name);
            }
            catch (Exception ex)
            {
                fcEquipmentRecords.Remove(key);
                fcEquipmentFailures.Add(key);
                for (int i = 0; i < decorative.Length; i++)
                    if (decorative[i] != null) decorative[i].enabled = oldStates[i];
                if (clone != null) UnityEngine.Object.Destroy(clone);
                if (slot != null) UnityEngine.Object.Destroy(slot);
                Debug.LogWarning("[FC EQUIPMENT] " + spec.Key + ": " + ex.Message);
            }
        }

        // Manuell abgelegte Gegenstaende bleiben an genau der Position, die
        // der Spieler gewaehlt hat. Nahe dem eigenen Lagerplatz werden sie
        // wieder an das fahrende Fahrzeug geparentet – ohne Snap/Teleport.
        private void FCUpdateExtinguisherWorldAnchors()
        {
            foreach (FCEquipmentRecord record in fcEquipmentRecords.Values)
            {
                if (record == null || record.Car == null || record.Item == null || record.Anchor == null) continue;
                Item item = record.Item;
                Transform t = item.transform;
                bool carried = item.Owner != null;
                // Nur tatsaechliches Original-Storage zeigt das kleine Fahrzeugmodell.
                // Bei Entnahme bleibt die Originaldarstellung der GameDatabase erhalten.
                bool inOriginalStorage = !carried && item.IsStored &&
                    t.parent == record.Anchor;
                FCEquipmentSetPrefabAppearance(record, inOriginalStorage);

                if (carried)
                {
                    record.WasHeld = true;
                    record.WasCarriedLastFrame = true;
                    record.TriopanDropObserved = false;
                    if (t.parent == record.Car) t.SetParent(null, true);
                    // Nicht lossyScale korrigieren! Die Handhalterung kann eine
                    // eigene Parent-Skalierung besitzen. Die lokale native
                    // Prefab-Skalierung ist die korrekte Ausgangsgroesse.
                    if (record.PrefabVisual != null)
                        FCEquipmentRestoreNativeLocalScale(t, record.NativeWorldScale);
                    continue;
                }

                // Die native Drop-Sequenz laeuft ueber Item.OnItemExchange.
                // Erst NACH dem Besitzerwechsel darf das Triopan den
                // ausgeklappten PlacedConnection-Zustand erhalten.
                if (record.WasCarriedLastFrame)
                {
                    record.WasCarriedLastFrame = false;
                    if (record.PrefabVisual != null)
                        FCEquipmentRestoreNativeLocalScale(t, record.NativeWorldScale);
                    if (record.Item is PlaceableItem && !item.IsStored && !record.TriopanDropObserved)
                    {
                        record.TriopanDropObserved = true;
                        FCEquipmentEnsureTriopanOpened(record);
                    }
                }

                if (!record.WasHeld)
                {
                    if (t.parent != record.Car && t.parent != record.Anchor)
                        t.SetParent(record.Car, true);
                    continue;
                }

                // Nach der Entnahme auch am Boden native Groesse beibehalten.
                if (record.PrefabVisual != null && !item.IsStored)
                    FCEquipmentRestoreNativeLocalScale(t, record.NativeWorldScale);

                float distance = Vector3.Distance(t.position, record.Anchor.position);
                if (distance <= FC_EXT_RETURN_RADIUS)
                {
                    if (t.parent != record.Car && t.parent != record.Anchor)
                        t.SetParent(record.Car, true);
                }
                else if (t.parent == record.Car)
                    t.SetParent(null, true);
            }
        }

        private void FCCleanupEquipment()
        {
            foreach (FCEquipmentRecord record in fcEquipmentRecords.Values)
            {
                if (record == null) continue;
                if (record.DecorativeRenderers != null)
                    for (int i = 0; i < record.DecorativeRenderers.Length; i++)
                        if (record.DecorativeRenderers[i] != null)
                            record.DecorativeRenderers[i].enabled = record.DecorativeStates[i];
                if (record.ItemObject != null) Destroy(record.ItemObject);
                if (record.Anchor != null) Destroy(record.Anchor.gameObject);
            }
            fcEquipmentRecords.Clear();
            fcEquipmentFailures.Clear();
            fcEquipmentUnresolvedLogged.Clear();
            fcEquipmentPrefabCache.Clear();
            fcEquipmentLastDatabase = null;
        }


        // F10: Aufnahmebedingungen der erzeugten Original-Items protokollieren.
        // Reine Diagnose, greift nicht in das Aufheben oder die Tastenbelegung ein.


    }
}