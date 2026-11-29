#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Unity.Mono;
using HarmonyLib;
using UnityEngine;

namespace Notruf112ModMenu
{
    // Eigenstaendiges FireControl-Erweiterungsplugin: keine Aenderung in Main.cs.
    // Animiert kollisionsfreie Visuals- und Cockpit-Rendergruppen.
    // Rigidbody, WheelCollider, Bremskraft, KI und Netzwerk-Transform bleiben unveraendert.
    [BepInPlugin("de.notruf112.firecontrol.brakedive", "Fire Control Vehicle Brake Dive", "2.1.0")]
    public sealed class FCVehicleBrakeDive : BaseUnityPlugin
    {
        // Fahrzeuge werden automatisch beim Spawn
        // und waehrend der ersten 35 Sekunden nach Szenenstart registriert.
        // Diese kurze Nachpruefung faengt spaet initialisierte Visuals ab.

        private Harmony? patch;
        private static FCVehicleBrakeDive? instance;
        private static readonly HashSet<int> attached = new HashSet<int>();
        private static readonly BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private void Awake()
        {
            instance = this;
            StartCoroutine(InstallAndAttach());
        }

        private IEnumerator InstallAndAttach()
        {
            // Fahrzeugtypen sind beim BepInEx-Awake ggf. noch nicht geladen.
            Type? carType = null;
            for (int attempt = 0; attempt < 30 && carType == null; attempt++)
            {
                carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                if (carType == null) yield return new WaitForSecondsRealtime(1f);
            }
            if (carType == null)
            {
                Logger.LogWarning("[BrakeDive] Car-Typ nicht gefunden; Effekt nicht aktiviert.");
                yield break;
            }

            // Nur Spawn-Ereignisse, keine periodischen Ressourcen- oder Szenenscans.
            MethodInfo? spawn = AccessTools.Method(carType, "OnNetworkSpawn");
            if (spawn != null)
            {
                try
                {
                    patch = new Harmony("de.notruf112.firecontrol.brakedive.spawn");
                    patch.Patch(spawn, postfix: new HarmonyMethod(typeof(FCVehicleBrakeDive), nameof(AfterCarSpawn)));
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("[BrakeDive] Spawn-Hook nicht verfuegbar: " + ex.Message);
                }
            }
            else Logger.LogWarning("[BrakeDive] OnNetworkSpawn fehlt; nur vorhandene Fahrzeuge werden erfasst.");

            // Alle bereits vorhandenen Fahrzeuge uebernehmen. Bei einem fruehen
            // Spawn kann die Visuals-Hierarchie noch unvollstaendig sein, daher
            // nur zeitlich begrenzte Nachversuche (keine dauernde Welt-Suche).
            yield return StartCoroutine(RegisterExistingDuringStartup(carType));
        }

        private IEnumerator RegisterExistingDuringStartup(Type carType)
        {
            PropertyInfo? list = carType.GetProperty("List", StaticFlags);
            for (int attempt = 0; attempt < 35; attempt++)
            {
                if (list != null)
                {
                    try
                    {
                        if (list.GetValue(null, null) is IEnumerable cars)
                        {
                            foreach (object? item in cars)
                            {
                                if (!(item is Component car) || car == null ||
                                    !FCBrakeDiveBehaviour.IsSupportedVehicle(car.gameObject.name)) continue;
                                FCBrakeDiveBehaviour? existing = car.GetComponent<FCBrakeDiveBehaviour>();
                                if (existing == null || !existing.IsReady) Attach(car);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Hoechstens einmal ausgeben, um das Laufzeit-Log nicht zu fluten.
                        if (attempt == 0) Logger.LogWarning("[BrakeDive] Fahrzeugregistrierung: " + ex.Message);
                    }
                }
                yield return new WaitForSecondsRealtime(1f);
            }
        }

        private static void AfterCarSpawn(object __instance)
        {
            // Harmony-NetworkSpawn wird auf dem Unity-Hauptthread ausgefuehrt.
            if (instance != null && __instance is Component car && car != null)
                instance.Attach(car);
        }

        private FCBrakeDiveBehaviour? Attach(Component car)
        {
            if (car == null || !FCBrakeDiveBehaviour.IsSupportedVehicle(car.gameObject.name)) return null;
            int id = car.GetInstanceID();
            FCBrakeDiveBehaviour? existing = car.GetComponent<FCBrakeDiveBehaviour>();
            if (existing != null)
            {
                if (!existing.IsReady) existing.Initialize(car);
                return existing;
            }
            if (!attached.Add(id)) return null;
            FCBrakeDiveBehaviour behaviour = car.gameObject.AddComponent<FCBrakeDiveBehaviour>();
            behaviour.Initialize(car);
            // Initialisierung wird bei Bedarf durch die kurze Startphase wiederholt.
            return behaviour;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(instance, this)) instance = null;
            try { patch?.UnpatchSelf(); } catch { }
            patch = null;
            attached.Clear();
        }
    }

    [DefaultExecutionOrder(2000)]
    public sealed class FCBrakeDiveBehaviour : MonoBehaviour
    {
        // FireControl Brake Dive v2.1: zurueckhaltende Alltags-Federung fuer alle Fahrzeuge.
        // POL, PKW, NEF, NEF_OLD: besonders sanftes Standardprofil.
        // Schwere Einsatzfahrzeuge: leicht sichtbares, gut gedaempftes Bremsnicken.
        private const float MaxBrakeAngle = 0.55f;
        private const float MaxAccelerationAngle = 0.12f;
        private const float FullBrakeDeceleration = 6.5f;
        private const float FullAcceleration = 6.0f;
        private const float MinimumDrivingSpeed = 1.5f;
        private const float BrakeHoldSeconds = 0.08f;
        private const float BrakeReleaseSeconds = 0.14f;
        private const float BrakeImpulseDegreesPerSecond = 0.35f;
        private const float SpringFrequencyHz = 1.65f;
        private const float SpringDampingRatio = 0.95f;
        private const float MaxPitchVelocity = 3.0f;
        private const float MaxVisibleAngle = 0.75f;

        // Nur TLF, HLF, TLF3000, DLK, LF24, WLF, ELW, KEF, RTW.
        private const float HeavyMaxBrakeAngle = 0.95f;
        private const float HeavyMaxAccelerationAngle = 0.18f;
        private const float HeavyFullBrakeDeceleration = 6.0f;
        private const float HeavyBrakeHoldSeconds = 0.10f;
        private const float HeavyBrakeReleaseSeconds = 0.18f;
        private const float HeavyBrakeImpulseDegreesPerSecond = 0.55f;
        private const float HeavySpringFrequencyHz = 1.45f;
        private const float HeavySpringDampingRatio = 0.90f;
        private const float HeavyMaxPitchVelocity = 4.0f;
        private const float HeavyMaxVisibleAngle = 1.25f;

        private bool heavyVehicle;
        internal bool IsReady => initialized && animatedNodes.Count > 0 && enabled;
        internal string FailureReason { get; private set; } = "Noch nicht initialisiert";
        // Der native Car.OnNetworkSpawn setzt den GameObject-Namen auf den
        // tatsaechlichen Fahrzeugtyp (CarDesc.unitName), nicht auf den Squadnamen.
        // Dadurch bleibt die Erkennung auch bei FC_HALL_E1_...-Squads korrekt.
        internal static bool IsSupportedVehicle(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string key = name.Trim().ToUpperInvariant();
            int suffix = key.IndexOf('(');
            if (suffix >= 0) key = key.Substring(0, suffix).TrimEnd();
            switch (key)
            {
                case "TLF": case "HLF": case "TLF3000": case "DLK":
                case "LF24": case "WLF": case "ELW": case "KEF": case "RTW":
                case "POL": case "PKW": case "NEF": case "NEF_OLD": return true;
                default: return false;
            }
        }

        private static bool IsHeavyVehicle(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string key = name.Trim().ToUpperInvariant();
            int suffix = key.IndexOf('(');
            if (suffix >= 0) key = key.Substring(0, suffix).TrimEnd();
            switch (key)
            {
                case "TLF": case "HLF": case "TLF3000": case "DLK":
                case "LF24": case "WLF": case "ELW": case "KEF": case "RTW":
                    return true;
                default: return false;
            }
        }

        private Transform? visuals;
        private Rigidbody? body;
        private float previousForwardSpeed;
        private bool hasSpeedSample;
        private float brakeStrength;
        private float brakeHoldRemaining;
        private float accelerationStrength;
        private float desiredPitch;
        private float currentPitch;
        private float pitchVelocity;
        private bool initialized;
        private bool activeAnimation;
        private Transform? vehicleRoot;
        private readonly List<VisualNode> animatedNodes = new List<VisualNode>();
        // Gezielt nur ein Exemplar je Fahrzeugtyp untersuchen; kein wiederkehrender Scan.
        private static readonly HashSet<string> cockpitDiagnosedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<VisualNode> cockpitCanvasNodes = new List<VisualNode>();

        // Gespeicherte Darstellung, relativ zum originalen Fahrzeug-Transform.
        // Kein Collider, Rigidbody oder Animator wird veraendert.
        private sealed class VisualNode
        {
            internal Transform Transform = null!;
            internal Vector3 RootLocalPosition;
            internal Quaternion RootLocalRotation;
        }

        private struct VisualBranch
        {
            internal bool HasPhysicsOrAnimation;
            internal int Meshes;
        }

        // Cockpit-Anzeigen liegen je nach Fahrzeug-Prefab ausserhalb von Visuals.
        // Nur sichtbare, kollisionsfreie Unterzweige mitnehmen; Bedien- und
        // Physikkomponenten bleiben in ihrer urspruenglichen Hierarchie.
        private static bool IsCockpitGroupName(string name)
        {
            string n = name.ToLowerInvariant();
            return n.Contains("cockpit") || n.Contains("dashboard") ||
                n.Contains("instrument") || n.Contains("armatur") ||
                n.Contains("tacho") || n.Contains("speedometer") ||
                n.Contains("anzeige") || n.Contains("display") ||
                n.Contains("gauge") || n.Contains("interior");
        }

        private static bool IsChildOf(Transform node, Transform parent)
        {
            for (Transform? t = node; t != null; t = t.parent)
                if (t == parent) return true;
            return false;
        }

        private void DiscoverAdditionalCockpitNodes(Transform root, Transform visualsRoot)
        {
            // Einmalige Hierarchie-Erfassung bei der Fahrzeugregistrierung.
            // Visuals wird nicht doppelt aufgenommen.
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            var selected = new List<Transform>();
            foreach (Transform candidate in all)
            {
                if (candidate == null || candidate == root ||
                    IsChildOf(candidate, visualsRoot) ||
                    !IsCockpitGroupName(candidate.name)) continue;
                bool alreadyCovered = false;
                foreach (Transform parent in selected)
                {
                    if (IsChildOf(candidate, parent)) { alreadyCovered = true; break; }
                }
                if (!alreadyCovered) selected.Add(candidate);
            }

            foreach (Transform cockpit in selected)
            {
                if (animatedNodes.Count >= 350) break;
                var newlyFound = new List<VisualNode>();
                DiscoverVisualNodes(cockpit, newlyFound);
                // Nicht die bisher funktionierenden Visuals-Untergruppen durch
                // zu viele Cockpit-Objekte unbrauchbar machen.
                int available = Mathf.Min(48, 350 - animatedNodes.Count);
                for (int i = 0; i < newlyFound.Count && i < available; i++)
                    animatedNodes.Add(newlyFound[i]);
            }
        }

        // Welt-Raum-UI-Anzeigen (z.B. Tachometer oder Navi) sind keine MeshRenderer.
        // Sie wurden daher von v2.0 nicht erfasst. Nur komplette rein visuelle
        // Canvas-Hierarchien ohne Physik und ohne interaktive UI werden mitgenommen.
        // HUD/ScreenSpace-Canvas bleibt unberuehrt.
        private void DiscoverSafeCockpitCanvases(Transform root)
        {
            foreach (Canvas canvas in root.GetComponentsInChildren<Canvas>(true))
            {
                if (canvas == null || canvas.renderMode != RenderMode.WorldSpace) continue;
                Transform t = canvas.transform;
                bool alreadyMoved = false;
                foreach (VisualNode node in animatedNodes)
                    if (IsChildOf(t, node.Transform)) { alreadyMoved = true; break; }
                if (alreadyMoved) continue;
                bool blocked = t.GetComponentInChildren<Collider>(true) != null ||
                    t.GetComponentInChildren<Rigidbody>(true) != null ||
                    t.GetComponentInChildren<Joint>(true) != null;
                // Interaktive Anzeigen nicht von ihren Klickflaechen trennen.
                foreach (UnityEngine.UI.Selectable selectable in t.GetComponentsInChildren<UnityEngine.UI.Selectable>(true))
                    if (selectable != null) { blocked = true; break; }
                if (blocked) continue;
                // Ein nicht interaktives WorldSpace-Canvas ist eine sichere Rendergruppe.
                if (animatedNodes.Count >= 350) break;
                animatedNodes.Add(new VisualNode
                {
                    Transform = t,
                    RootLocalPosition = vehicleRoot!.InverseTransformPoint(t.position),
                    RootLocalRotation = Quaternion.Inverse(vehicleRoot.rotation) * t.rotation
                });
                cockpitCanvasNodes.Add(animatedNodes[animatedNodes.Count - 1]);
            }
        }

        private void DiagnoseCockpitOnce(Transform root)
        {
            string kind = root.name;
            if (kind != "LF24" && kind != "RTW" && kind != "POL") return;
            if (!cockpitDiagnosedTypes.Add(kind)) return;
            int matched = 0, shown = 0;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                string name = t.name;
                bool relevant = IsCockpitGroupName(name) ||
                    name.IndexOf("navi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("navigation", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("screen", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("needle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("zeiger", StringComparison.OrdinalIgnoreCase) >= 0;
                Component[] components = t.GetComponents<Component>();
                foreach (Component c in components)
                {
                    if (c == null) continue;
                    string typeName = c.GetType().Name;
                    if (typeName.IndexOf("Tacho", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        typeName.IndexOf("Canvas", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        typeName.IndexOf("Graphic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        typeName.IndexOf("Pointer", StringComparison.OrdinalIgnoreCase) >= 0)
                        relevant = true;
                }
                if (!relevant) continue;
                matched++;
                if (shown++ >= 40) continue;
                var path = new List<string>();
                for (Transform? q = t; q != null; q = q.parent)
                { path.Add(q.name); if (q == root) break; }
                path.Reverse();
                string componentNames = "";
                for (int i = 0; i < components.Length; i++)
                    if (components[i] != null && i < 12)
                        componentNames += (componentNames.Length == 0 ? "" : ",") + components[i].GetType().Name;
                bool covered = false;
                foreach (VisualNode node in animatedNodes)
                    if (IsChildOf(t, node.Transform)) { covered = true; break; }
                UnityEngine.Debug.Log("[BrakeDive COCKPIT] " + kind + " | " + string.Join("/", path.ToArray()) +
                    " | Komponenten=" + componentNames + " | animiert=" + covered);
            }
            UnityEngine.Debug.Log("[BrakeDive COCKPIT] " + kind + " | relevante Objekte=" + matched +
                " | Visual-Gruppen=" + animatedNodes.Count + " | WorldSpace-Canvases=" + cockpitCanvasNodes.Count);
        }

        private static bool IsWheelOrDynamicPart(string name)
        {
            string n = name.ToLowerInvariant();
            return n.Contains("wheel") || n.Contains("reifen") || n.Contains("felge") ||
                n.Contains("wiper") || n.Contains("scheibenwischer") ||
                n.Contains("rad_vl") || n.Contains("rad_vr") ||
                n.Contains("rad_hl") || n.Contains("rad_hr");
        }

        // Postorder-Kontrolle: nur komplette Teilbaeume OHNE Physik- oder Animations-
        // Komponenten bewegen. Bei unsicherem Elternobjekt tiefer nach sicheren
        // visuellen Zweigen suchen. Keine mehrfach verschachtelten Bewegungen.
        private VisualBranch DiscoverVisualNodes(Transform node, List<VisualNode> output)
        {
            bool blocked = node.GetComponent<Collider>() != null ||
                node.GetComponent<Rigidbody>() != null ||
                node.GetComponent<Joint>() != null ||
                node.GetComponent<Animator>() != null ||
                node.GetComponent<Animation>() != null ||
                node.GetComponent<SkinnedMeshRenderer>() != null ||
                IsWheelOrDynamicPart(node.name);
            int meshes = node.GetComponent<MeshRenderer>() != null ? 1 : 0;
            var childBranches = new List<VisualNode>();
            for (int i = 0; i < node.childCount; i++)
            {
                Transform child = node.GetChild(i);
                if (child == null) continue;
                var branch = DiscoverVisualNodes(child, childBranches);
                blocked |= branch.HasPhysicsOrAnimation;
                meshes += branch.Meshes;
            }
            if (!blocked && meshes > 0)
            {
                // Sicherer kompletter Teilbaum; Kinder nicht separat erfassen.
                var safe = new VisualNode
                {
                    Transform = node,
                    RootLocalPosition = vehicleRoot!.InverseTransformPoint(node.position),
                    RootLocalRotation = Quaternion.Inverse(vehicleRoot.rotation) * node.rotation
                };
                output.Add(safe);
            }
            else
            {
                // Untergeordnete sichere Zweige trotz problematischem Elternobjekt nutzen.
                output.AddRange(childBranches);
            }
            return new VisualBranch { HasPhysicsOrAnimation = blocked, Meshes = meshes };
        }

        internal void Initialize(Component car)
        {
            FailureReason = "";
            initialized = false;
            heavyVehicle = IsHeavyVehicle(car.gameObject.name);
            body = car.GetComponent<Rigidbody>();
            Transform root = car.transform;
            Transform? candidate = root.Find("Visuals");
            if (body == null) { FailureReason = "Rigidbody fehlt"; enabled = false; return; }
            if (candidate == null) { FailureReason = "Transform 'Visuals' fehlt"; enabled = false; return; }

            visuals = candidate;
            vehicleRoot = root;
            animatedNodes.Clear();
            cockpitCanvasNodes.Clear();
            // Nicht das ganze Visuals-Objekt drehen: dort liegen die eigentlichen
            // Collider. Nur sichere Unterbaeume mit MeshRenderer erfassen.
            // Cockpit-Untergruppen ausserhalb von Visuals separat einschliessen.
            DiscoverVisualNodes(candidate, animatedNodes);
            DiscoverAdditionalCockpitNodes(root, candidate);
            DiscoverSafeCockpitCanvases(root);
            DiagnoseCockpitOnce(root);
            if (animatedNodes.Count == 0)
            {
                FailureReason = "Keine kollisionsfreien Mesh-Untergruppen in Visuals gefunden";
                enabled = false;
                return;
            }
            // Wenn das Prefab seine Hierarchie ungewoehnlich gross aufbaut,
            // nicht hunderte bis tausende Transform-Schreibzugriffe pro Frame machen.
            if (animatedNodes.Count > 350)
            {
                FailureReason = "Zu viele visuelle Untergruppen (" + animatedNodes.Count + ")";
                animatedNodes.Clear();
                enabled = false;
                return;
            }
            previousForwardSpeed = Vector3.Dot(body.velocity, root.forward);
            hasSpeedSample = true;
            initialized = true;
            enabled = true;
        }

        private void FixedUpdate()
        {
            if (!initialized || body == null || visuals == null) return;
            float dt = Time.fixedDeltaTime;
            if (dt <= 0f) return;

            // Verzögerung in Fahrzeuglängsrichtung, nicht globale Geschwindigkeit.
            float forwardSpeed = Vector3.Dot(body.velocity, transform.forward);
            if (!hasSpeedSample)
            {
                previousForwardSpeed = forwardSpeed;
                hasSpeedSample = true;
                return;
            }
            float acceleration = Mathf.Clamp((forwardSpeed - previousForwardSpeed) / dt, -20f, 20f);
            previousForwardSpeed = forwardSpeed;

            // Unterbindet falsches Eintauchen bei kleinen Bewegungen am Stand.
            float brake = forwardSpeed > -0.3f &&
                          Mathf.Max(Mathf.Abs(forwardSpeed), Mathf.Abs(forwardSpeed - acceleration * dt)) > MinimumDrivingSpeed
                ? Mathf.Clamp01(-acceleration / (heavyVehicle ? HeavyFullBrakeDeceleration : FullBrakeDeceleration)) : 0f;
            float accel = forwardSpeed >= MinimumDrivingSpeed
                ? Mathf.Clamp01(acceleration / FullAcceleration) : 0f;

            // Kurze kräftige Verzögerungen werden für einen Moment gehalten.
            // Genau das fehlte in v1.1: Der Zielwinkel konnte im nächsten Frame
            // schon wieder null sein, bevor die Feder sichtbar reagierte.
            if (brake > 0.12f)
            {
                if (brake > brakeStrength + 0.15f && brakeHoldRemaining <= 0f)
                    pitchVelocity = Mathf.Clamp(pitchVelocity + brake * (heavyVehicle ? HeavyBrakeImpulseDegreesPerSecond : BrakeImpulseDegreesPerSecond),
                        -(heavyVehicle ? HeavyMaxPitchVelocity : MaxPitchVelocity),
                        heavyVehicle ? HeavyMaxPitchVelocity : MaxPitchVelocity);
                brakeStrength = Mathf.Max(brakeStrength, brake);
                brakeHoldRemaining = heavyVehicle ? HeavyBrakeHoldSeconds : BrakeHoldSeconds;
            }
            else
            {
                brakeHoldRemaining = Mathf.Max(0f, brakeHoldRemaining - dt);
                if (brakeHoldRemaining <= 0f)
                    brakeStrength = Mathf.MoveTowards(brakeStrength, 0f, dt / (heavyVehicle ? HeavyBrakeReleaseSeconds : BrakeReleaseSeconds));
            }

            accelerationStrength = Mathf.MoveTowards(accelerationStrength, accel,
                dt * (accel > accelerationStrength ? 8f : 3f));
            desiredPitch = (heavyVehicle ? HeavyMaxBrakeAngle : MaxBrakeAngle) * brakeStrength
                - (heavyVehicle ? HeavyMaxAccelerationAngle : MaxAccelerationAngle) * accelerationStrength;
        }

        private void LateUpdate()
        {
            if (!initialized || visuals == null || vehicleRoot == null) return;
            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt <= 0f) return;

            // Stark gedaempfte Feder: sanfte Bewegung und schnelles Ausschwingen
            // ohne uebertriebenes Nicken oder mehrfache grosse Nachschwinger.
            float omega = 2f * Mathf.PI * (heavyVehicle ? HeavySpringFrequencyHz : SpringFrequencyHz);
            float damping = heavyVehicle ? HeavySpringDampingRatio : SpringDampingRatio;
            float maxVelocity = heavyVehicle ? HeavyMaxPitchVelocity : MaxPitchVelocity;
            float maxAngle = heavyVehicle ? HeavyMaxVisibleAngle : MaxVisibleAngle;
            int steps = Mathf.Max(1, Mathf.CeilToInt(dt / 0.008f));
            float step = dt / steps;
            for (int i = 0; i < steps; i++)
            {
                float force = omega * omega * (desiredPitch - currentPitch)
                    - 2f * damping * omega * pitchVelocity;
                pitchVelocity = Mathf.Clamp(pitchVelocity + force * step,
                    -maxVelocity, maxVelocity);
                currentPitch = Mathf.Clamp(currentPitch + pitchVelocity * step,
                    -maxAngle, maxAngle);
            }

            if (Mathf.Abs(currentPitch) < 0.002f && Mathf.Abs(desiredPitch) < 0.002f &&
                Mathf.Abs(pitchVelocity) < 0.01f)
            {
                if (activeAnimation) ApplyVisualPitch(0f);
                activeAnimation = false;
                return;
            }

            ApplyVisualPitch(currentPitch);
            activeAnimation = true;
        }

        private void ApplyVisualPitch(float angle)
        {
            if (vehicleRoot == null) return;
            // Im Fahrzeugkoordinatensystem um eine Achse etwa auf Fahrgestellhoehe
            // drehen. Die Rotation bleibt strikt auf Render-Untergruppen beschraenkt.
            Vector3 pivot = vehicleRoot.TransformPoint(new Vector3(0f, 1.1f, 0f));
            Quaternion pitch = Quaternion.AngleAxis(angle, vehicleRoot.right);
            Quaternion rootRotation = vehicleRoot.rotation;
            foreach (VisualNode item in animatedNodes)
            {
                Transform t = item.Transform;
                if (t == null) continue;
                Vector3 restWorld = vehicleRoot.TransformPoint(item.RootLocalPosition);
                Quaternion restRotation = rootRotation * item.RootLocalRotation;
                t.SetPositionAndRotation(pivot + pitch * (restWorld - pivot), pitch * restRotation);
            }
        }

        private void OnDestroy()
        {
            if (activeAnimation) ApplyVisualPitch(0f);
            animatedNodes.Clear();
        }
    }
}
