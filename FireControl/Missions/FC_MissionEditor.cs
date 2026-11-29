#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8625
using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Xml.Serialization;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using ParkingSpots;
using com.crenetic.Notruf2019.Situation;

namespace Notruf112ModMenu
{
    // FireControl 3.5.0: internes Editor-Modul, kein zweites Plugin.
    // Main.cs ruft Initialize, Update, DrawOverlay und Shutdown auf.
    // MissionControl.cs ruft OpenPage und DrawPage auf.
    public partial class ModMenu
    {
        private const string FCMissionEditorVersion = "0.9.15";
        private const BindingFlags FCMEditorFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        [Serializable]
        public class FCMEditorProject
        {
            public string id = Guid.NewGuid().ToString("N");
            public string title = "Neuer FireControl-Einsatz";
            public string category = "Fahrzeugeinsatz";
            // Bleiben zur Kompatibilitaet mit XML aus 0.4.x erhalten; werden nicht verwendet.
            public string baseMission = "";
            public string place = "";
            public int variation = -1;
            public string squads = "LF24";
            public bool allAvailable;
            public string description = "";
            public List<FCMEditorObject> objects = new List<FCMEditorObject>();
            public List<FCMEditorParking> parking = new List<FCMEditorParking>();
            public List<FCMEditorTask> tasks = new List<FCMEditorTask>();
        }

        [Serializable]
        public class FCMEditorObject
        {
            public string id = Guid.NewGuid().ToString("N");
            public string prefab = "";
            public float x, y, z, yaw, scale = 1f;
        }

        [Serializable]
        public class FCMEditorParking
        {
            public string id = Guid.NewGuid().ToString("N");
            public string squad = "LF24";
            public bool placed;
            public float x, y, z, yaw;
            public float entryDistance = 15f;
            public bool roadPlaced;
            public float roadX, roadY, roadZ;
            public float exitDistance = 15f;
        }

        [Serializable]
        public class FCMEditorTask
        {
            public string id = Guid.NewGuid().ToString("N");
            public string title = "Neue Aufgabe";
        }

        private sealed class FCMEditorAsset
        {
            public string key;
            public string display;
            public string origin;
            public GameObject source;
            public AssetBundle bundle;
            public string bundlePath;
        }

        private bool fcMissionEditorInitialized;
        private bool fcMissionEditorPageOpen;
        private FCMEditorProject fcMissionEditorProject = new FCMEditorProject();
        private readonly Dictionary<string, FCMEditorAsset> fcMissionEditorAssets = new Dictionary<string, FCMEditorAsset>();
        private readonly List<FCMEditorAsset> fcMissionEditorVisibleAssets = new List<FCMEditorAsset>();
        private readonly Dictionary<string, GameObject> fcMissionEditorPlacedVisuals = new Dictionary<string, GameObject>();
        private readonly List<GameObject> fcMissionEditorParkingVisuals = new List<GameObject>();
        private readonly HashSet<string> fcMissionEditorCompletedTasks = new HashSet<string>();
        private string fcMissionEditorDirectory = "", fcMissionEditorLogPath = "", fcMissionEditorStatus = "Bereit";
        private string fcMissionEditorSelectedPrefab = "", fcMissionEditorAssetFilter = "", fcMissionEditorNewTask = "";
        private string fcMissionEditorSelectedSquad = "", fcMissionEditorOriginFilter = "Alle";
        private bool fcMissionEditorDeleteConfirm;
        private string fcMissionEditorVehicleFilter = "";
        private Vector2 fcMissionEditorPageScroll, fcMissionEditorPrefabScroll;
        private int fcMissionEditorTool, fcMissionEditorSelectedObjectIndex = -1;
        private int fcMissionEditorScanCount, fcMissionEditorScanBundles, fcMissionEditorScanFailure;
        private bool fcMissionEditorFlying, fcMissionEditorScenarioActive, fcMissionEditorNativeComponents;
        private Camera fcMissionEditorCamera, fcMissionEditorPreviousCamera;
        private bool fcMissionEditorPreviousCameraEnabled;
        private float fcMissionEditorYaw, fcMissionEditorPitch, fcMissionEditorSpeed = 15f;
        private Vector3 fcMissionEditorLastMousePosition;
        private bool fcMissionEditorHasMousePosition;
        private bool fcMissionEditorMouseDragMode;
        private CursorLockMode fcMissionEditorPreviousCursorLock;
        private bool fcMissionEditorPreviousCursorVisible;
        private readonly Dictionary<string, float> fcMissionEditorClosestGoalDistance = new Dictionary<string, float>();
        private bool fcMissionEditorPlacementArmed;
        private bool fcMissionEditorCameraDragWasHeld;
        private int fcMissionEditorMouseDiagnosticFrames;
        private GameObject fcMissionEditorHoverVisual, fcMissionEditorScenarioRoot;
        private readonly List<GameObject> fcMissionEditorScenarioObjects = new List<GameObject>();
        private float fcMissionEditorScenarioStarted;
        private float fcMissionEditorPlacementYaw;
        private Vector3 fcMissionEditorAimPoint;
        private bool fcMissionEditorAimValid;
        private GameObject fcMissionEditorAimMarker;
        private float fcMissionEditorPlacementCooldown;
        private string fcMissionEditorRunningProjectId = "";
        private readonly Dictionary<string, string> fcMissionEditorProjectFileById = new Dictionary<string, string>();
        private string fcMissionEditorScenarioOutcome = "";
        // Robuste Steuerung: ein expliziter Modus, automatisches Aktivieren
        // bei Prefabwahl und feste Tasten (1/2/0). Niemals bei Vorschaufehler
        // unbemerkt das Werkzeug deaktivieren.
        private string fcMissionEditorToolMessage = "Fahrzeug auswaehlen und Parkposition setzen";
        private int fcMissionEditorVisualNodes;
        private bool fcMissionEditorPreviewFailed;
        private string fcMissionEditorPreviewFailedPrefab = "";
        private const int FCMissionEditorMaxVisualNodes = 280;
        private const int FCMissionEditorMaxVisualMeshes = 150;
        private const int FCMissionEditorMaxAssetRows = 75;
        // Nur diese eigens erzeugte Situation darf native KI-Ereignisse erhalten.
        private SituationSceneData fcMissionEditorNativeSituation;
        // SituationSceneData.PlaceName setzt in Originalmissionen ein gueltiges
        // Place-Objekt voraus. Eigene Fahrzeugmissionen haben dieses Objekt
        // nicht. Nur fuer unsere eigene Situation den Namen bereitstellen.
        private static SituationSceneData fcMissionEditorPlaceNameSituation;
        private static string fcMissionEditorPlaceNameText = "FireControl Einsatzort";
        private static bool fcMissionEditorPlaceNameLogged;
        private static Harmony fcMissionEditorPlaceNameHarmony;
        private const string FCMissionEditorPlaceNamePatchId = "firecontrol.missioneditor.placename.091";
        // Ausschliesslich eigene, aktive Missionsparkplaetze: keine Originalmission beeinflussen.
        private static readonly HashSet<IParkingSpot> fcMissionEditorOwnedSpots = new HashSet<IParkingSpot>();
        private static Harmony fcMissionEditorArrivalHarmony;
        private static readonly MethodInfo fcMissionEditorNativeApplyConditions =
            typeof(AINodeSensor).GetMethod("ApplyConditions", BindingFlags.NonPublic | BindingFlags.Instance);
        private readonly HashSet<string> fcMissionEditorNavHintSent = new HashSet<string>();
        private readonly HashSet<string> fcMissionEditorAtScene = new HashSet<string>();
        private Component fcMissionEditorGongSource; // AudioModule wird zur Laufzeit per Reflection geladen
        private const string FCMissionEditorArrivalPatchId = "firecontrol.missioneditor.arrival.098";

        // Die native Zielbedingung kann nach einem kurzen Halt zwischen zwei
        // AINodeSensor-Ticks verpasst werden. Wir pruefen NUR die Originalbedingungen
        // und rufen DANN die originale ApplyConditions()-Methode auf. Kein Teleport,
        // kein direktes SetState und keine Manipulation fremder Missionen.
        private static void FCMissionEditorArrivalTickPostfix(AINodeSensor __instance,
            OpenWorld.AI.AICarInfo info, ref OpenWorld.AI.AICarBlackboard blackboard)
        {
            if (__instance == null || info == null || !info.Drive) return;
            IParkingSpot spot = info.Target;
            if (spot == null || !fcMissionEditorOwnedSpots.Contains(spot)) return;
            // Auch wenn der Uebergang vom Strassenpfad in NodeControl ausbleibt,
            // darf der originale Abschluss erfolgen, sobald wirklich geparkt wurde.
            if (!spot.IsInside(info.Position, info.OBBSize) || !spot.HasSameDir(info.Direction)) return;
            // Keine automatische Abnahme bei rollendem Fahrzeug. Insbesondere
            // bei der DLK muss die Fahrzeugphysik wirklich stehen.
            // Direkter Zugriff auf info.car wuerde die nicht referenzierte
            // Vehicle.dll (IAIControlableCar) als Build-Abhaengigkeit erzwingen.
            // Deshalb den nativen Stillstand ueber Reflection lesen.
            if (Mathf.Abs(info.Speed) > 0.35f) return;
            object nativeCar = FCMissionEditorReadMember(info, "car");
            if (nativeCar == null || !object.Equals(FCMissionEditorReadMember(nativeCar, "HasStopped"), true)) return;
            if (fcMissionEditorNativeApplyConditions == null) return;
            try
            {
                object[] parameters = {
                    ParkingSpots.Node.Condition.TargetReached, info, blackboard, -1
                };
                fcMissionEditorNativeApplyConditions.Invoke(__instance, parameters);
                blackboard = (OpenWorld.AI.AICarBlackboard)parameters[2];
                Debug.Log("[FC MISSION] [AI_ARRIVAL_NATIVE] Originale Zielabnahme nach Stopp; " +
                    "Position=" + info.Position + " | Ziel=" + spot.parkPosition +
                    " | StateReached=" + info.HasState(OpenWorld.AI.AICarInfo.State.TargetReached));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[FC MISSION] [AI_ARRIVAL_NATIVE_ERROR] " + ex);
            }
        }

        private void FCMissionEditorInstallArrivalFix()
        {
            try
            {
                MethodInfo tick = typeof(AINodeSensor).GetMethod("Tick", FCMEditorFlags);
                MethodInfo post = typeof(ModMenu).GetMethod(nameof(FCMissionEditorArrivalTickPostfix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (tick == null || post == null || fcMissionEditorNativeApplyConditions == null)
                {
                    FCMissionEditorLog("AI_ARRIVAL_PATCH_UNAVAILABLE", "Native AINodeSensor-Methoden fehlen");
                    return;
                }
                if (fcMissionEditorArrivalHarmony == null)
                {
                    fcMissionEditorArrivalHarmony = new Harmony(FCMissionEditorArrivalPatchId);
                    fcMissionEditorArrivalHarmony.Patch(tick, postfix: new HarmonyMethod(post));
                }
                FCMissionEditorLog("AI_ARRIVAL_PATCH", "Native Parkbestätigung nur fuer eigene Missionen installiert");
            }
            catch (Exception ex) { FCMissionEditorLog("AI_ARRIVAL_PATCH_ERROR", ex.ToString()); }
        }

        private void FCMissionEditorRefreshDriverNav(object squad, IParkingSpot spot, string name)
        {
            if (spot == null || squad == null || fcMissionEditorNavHintSent.Contains(name)) return;
            try
            {
                object agentsObj = FCMissionEditorReadMember(squad, "Agents");
                IEnumerable agents = agentsObj as IEnumerable;
                if (agents == null) return;
                foreach (object agent in agents)
                {
                    if (Convert.ToString(FCMissionEditorReadMember(agent, "IsPlayer")) != "True") continue;
                    object seat = FCMissionEditorReadMember(agent, "Seat");
                    if (seat == null || Convert.ToString(FCMissionEditorReadMember(seat, "IsDriver")) != "True") continue;
                    MethodInfo hint = agent.GetType().GetMethod("SetPlayerParkingSpotHint", FCMEditorFlags,
                        null, new [] { typeof(IParkingSpot) }, null);
                    if (hint == null) { FCMissionEditorLog("AI_NAV_NO_METHOD", name); return; }
                    hint.Invoke(agent, new object[] { spot });
                    fcMissionEditorNavHintSent.Add(name);
                    FCMissionEditorLog("AI_NAV_HINT", name + " | Natives Fahrer-Navi auf Missionsparkplatz gesetzt (ID=" + spot.ID + ")");
                    return;
                }
            }
            catch (Exception ex) { FCMissionEditorLog("AI_NAV_ERROR", name + " | " + ex.Message); }
        }


        private bool fcMissionEditorNativeAiDispatched;
        private bool fcMissionEditorNativeAiRequested = true;
        private bool fcMissionEditorNativeReturnRequested;
        private bool fcMissionEditorFireIgnitionAttempted;
        private bool fcMissionEditorFireWasBurning;
        private int fcMissionEditorFireIgnitionSucceeded;
        private Coroutine fcMissionEditorNativeStartRoutine;
        private Coroutine fcMissionEditorFireRoutine;
        private readonly List<Component> fcMissionEditorFireObjects = new List<Component>();
        private bool fcMissionEditorSuppressedVisuals;
        private readonly List<string> fcMissionEditorCachedSquads = new List<string>();
        private float fcMissionEditorNextSquadRefresh;
        private float fcMissionEditorLastAiDiag;
        private readonly HashSet<string> fcMissionEditorOpenedHallGates = new HashSet<string>();
        private static Type fcMissionEditorGatewayType;
        private float fcMissionEditorLastFireDiag;
        private float fcMissionEditorLastActionTime;
        private string fcMissionEditorLastAction = "Bereit";


        // Originale Einsaetze bleiben vollstaendig unangetastet: Der Getter wird
        // ausschliesslich bei Referenzgleichheit mit unserer Situation ersetzt.
        private static bool FCMissionEditorPlaceNamePrefix(SituationSceneData __instance, ref string __result)
        {
            if (__instance == null || !ReferenceEquals(__instance, fcMissionEditorPlaceNameSituation))
                return true;
            __result = string.IsNullOrWhiteSpace(fcMissionEditorPlaceNameText)
                ? "FireControl Einsatzort" : fcMissionEditorPlaceNameText;
            if (!fcMissionEditorPlaceNameLogged)
            {
                fcMissionEditorPlaceNameLogged = true;
                Debug.Log("[FC MISSION] [AI_PLACENAME_FIX] Eigenen Einsatznamen fuer die DriveTo-KI bereitgestellt: " + __result);
            }
            return false;
        }

        private void FCMissionEditorInstallPlaceNameFix()
        {
            try
            {
                MethodInfo getter = typeof(SituationSceneData).GetProperty("PlaceName", FCMEditorFlags)?.GetGetMethod(true);
                MethodInfo prefix = typeof(ModMenu).GetMethod(nameof(FCMissionEditorPlaceNamePrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (getter == null || getter.ReturnType != typeof(string) || prefix == null)
                {
                    FCMissionEditorLog("AI_PLACENAME_PATCH_UNAVAILABLE", "SituationSceneData.PlaceName-Getter fehlt oder hat unerwarteten Typ");
                    return;
                }
                if (fcMissionEditorPlaceNameHarmony == null)
                {
                    fcMissionEditorPlaceNameHarmony = new Harmony(FCMissionEditorPlaceNamePatchId);
                    fcMissionEditorPlaceNameHarmony.Patch(getter, prefix: new HarmonyMethod(prefix));
                }
                FCMissionEditorLog("AI_PLACENAME_PATCH", "NullReferenceException im DriveTo.PlaceName fuer eigene Missionen abgefangen");
            }
            catch (Exception ex) { FCMissionEditorLog("AI_PLACENAME_PATCH_ERROR", ex.ToString()); }
        }

        private void FCMissionEditorInitialize()
        {
            if (fcMissionEditorInitialized) return;
            fcMissionEditorDirectory = Path.Combine(Paths.ConfigPath, "FireControl", "Missions");
            fcMissionEditorLogPath = Path.Combine(Paths.ConfigPath, "FireControl", "MissionEditor.log");
            try
            {
                Directory.CreateDirectory(fcMissionEditorDirectory);
                fcMissionEditorInitialized = true;
                FCMissionEditorLog("BOOT", "FireControl-Missionseditor " + FCMissionEditorVersion + " gestartet (integriert, ohne Originalmission)");
                FCMissionEditorInstallPlaceNameFix(); // nur fuer eigenen Einsatzkontext, Originalmissionen unveraendert
                FCMissionEditorInstallArrivalFix();
            }
            catch (Exception ex) { Debug.LogError("[FC MISSION] INIT " + ex); }
        }

        private void FCMissionEditorShutdown()
        {
            FCMissionEditorExitFly(false);
            FCMissionEditorStopScenario();
            FCMissionEditorClearVisuals();
            if (fcMissionEditorAimMarker != null) Destroy(fcMissionEditorAimMarker);
            fcMissionEditorAimMarker = null;
            fcMissionEditorInitialized = false;
        }

        private void FCMissionEditorLog(string kind, string message)
        {
            fcMissionEditorStatus = message;
            string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] [" + kind + "] " + message;
            Debug.Log("[FC MISSION] " + line);
            try { if (fcMissionEditorLogPath.Length > 0) File.AppendAllText(fcMissionEditorLogPath, line + Environment.NewLine); }
            catch (Exception ex) { Debug.LogWarning("[FC MISSION] Logdatei: " + ex.Message); }
        }

        private void FCMissionEditorSetTool(int tool, string reason)
        {
            if (tool == 1)
            {
                if (string.IsNullOrEmpty(fcMissionEditorSelectedPrefab))
                {
                    fcMissionEditorToolMessage = "Kein Prefab ausgewaehlt. Zuerst ein Prefab in der Liste anklicken.";
                    FCMissionEditorLog("TOOL", fcMissionEditorToolMessage);
                    return;
                }
                GameObject prefab = FCMissionEditorResolveAsset(fcMissionEditorSelectedPrefab);
                if (prefab == null)
                {
                    fcMissionEditorToolMessage = "Prefab nicht ladbar: " + fcMissionEditorSelectedPrefab;
                    FCMissionEditorLog("ERROR", fcMissionEditorToolMessage);
                    return;
                }
            }
            else if (tool == 2 && string.IsNullOrWhiteSpace(fcMissionEditorSelectedSquad))
            {
                fcMissionEditorSelectedSquad = "LF24";
            }
            fcMissionEditorTool = tool;
            fcMissionEditorPreviewFailed = false;
            fcMissionEditorPreviewFailedPrefab = "";
            fcMissionEditorToolMessage = tool == 1
                ? "OBJEKT: " + fcMissionEditorSelectedPrefab
                : tool == 2 ? "PARKPLATZ: " + fcMissionEditorSelectedSquad : "ANSEHEN";
            if (fcMissionEditorHoverVisual != null) Destroy(fcMissionEditorHoverVisual);
            fcMissionEditorHoverVisual = null;
            FCMissionEditorLog("TOOL", fcMissionEditorToolMessage + " | Quelle=" + reason);
        }

        private void FCMissionEditorLogAction(string action, string message)
        {
            fcMissionEditorLastAction = action + ": " + message;
            fcMissionEditorLastActionTime = Time.unscaledTime;
            FCMissionEditorLog(action, message);
        }

        private void FCMissionEditorBeginPlacement(int tool)
        {
            FCMissionEditorSetTool(tool, "Direktstart");
            if (fcMissionEditorTool == tool) FCMissionEditorEnterFly();
        }

        private string FCMissionEditorProjectPath => Path.Combine(fcMissionEditorDirectory, fcMissionEditorProject.id + ".xml");

        private void FCMissionEditorSave()
        {
            try
            {
                Directory.CreateDirectory(fcMissionEditorDirectory);
                if (string.IsNullOrWhiteSpace(fcMissionEditorProject.title))
                    fcMissionEditorProject.title = "Neuer Fahrzeug-Einsatz";
                string target = FCMissionEditorProjectPath;
                string temp = target + ".tmp";
                using (var stream = File.Create(temp)) new XmlSerializer(typeof(FCMEditorProject)).Serialize(stream, fcMissionEditorProject);
                if (File.Exists(target))
                {
                    try { File.Replace(temp, target, target + ".bak"); }
                    catch (PlatformNotSupportedException) { File.Copy(target, target + ".bak", true); File.Copy(temp, target, true); File.Delete(temp); }
                }
                else File.Move(temp, target);
                FCMissionEditorLog("SAVE", "Gespeichert: " + fcMissionEditorProject.title + " (Fahrzeuge=" + fcMissionEditorProject.parking.Count + ", Parkpositionen=" + fcMissionEditorProject.parking.Count(x => x.placed) + ")");
                // Der Tab EINSÄTZE zeigt die neue Datei unmittelbar an.
                FCRefreshSavedMissions(true);
            }
            catch (Exception ex) { FCMissionEditorLog("ERROR", "Speichern fehlgeschlagen: " + ex); }
        }

        private void FCMissionEditorLoad(string filename)
        {
            if (fcMissionEditorScenarioActive) { FCMissionEditorLog("ERROR", "Szenario vor dem Laden beenden"); return; }
            try
            {
                FCMEditorProject loaded;
                using (var stream = File.OpenRead(filename)) loaded = (FCMEditorProject)new XmlSerializer(typeof(FCMEditorProject)).Deserialize(stream);
                if (loaded == null) throw new InvalidDataException("XML enthaelt kein Projekt");
                if (loaded.objects == null) loaded.objects = new List<FCMEditorObject>();
                if (loaded.parking == null) loaded.parking = new List<FCMEditorParking>();
                if (loaded.tasks == null) loaded.tasks = new List<FCMEditorTask>();
                foreach (FCMEditorParking oldPark in loaded.parking)
                    if (!oldPark.placed && (oldPark.x != 0f || oldPark.y != 0f || oldPark.z != 0f)) oldPark.placed = true;
                if (string.IsNullOrEmpty(loaded.id)) loaded.id = Guid.NewGuid().ToString("N");
                fcMissionEditorProject = loaded;
                fcMissionEditorSelectedObjectIndex = -1;
                FCMissionEditorClearVisuals();
                FCMissionEditorLog("LOAD", "Projekt geladen: " + loaded.title);
            }
            catch (Exception ex) { FCMissionEditorLog("ERROR", "Laden fehlgeschlagen: " + ex); }
        }

        // Listung im originalen FireControl-Tab "Einsaetze".
        private List<string> FCMissionEditorListSavedProjects()
        {
            try
            {
                Directory.CreateDirectory(fcMissionEditorDirectory);
                return Directory.GetFiles(fcMissionEditorDirectory, "*.xml")
                    .OrderBy(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                FCMissionEditorLog("ERROR", "Missionsliste: " + ex.Message);
                return new List<string>();
            }
        }

        private string FCMissionEditorGetProjectDisplayName(string file)
        {
            try
            {
                using (FileStream stream = File.OpenRead(file))
                {
                    FCMEditorProject project = new XmlSerializer(typeof(FCMEditorProject)).Deserialize(stream) as FCMEditorProject;
                    if (project != null) return project.title + "   [" + project.category + "]   | " +
                        (project.objects == null ? 0 : project.objects.Count) + " Objekte";
                }
            }
            catch (Exception ex) { FCMissionEditorLog("ERROR", "Mission unlesbar: " + Path.GetFileName(file) + " | " + ex.Message); }
            return Path.GetFileNameWithoutExtension(file) + " [nicht lesbar]";
        }

        private void FCMissionEditorStartSavedProject(string path)
        {
            if (fcMissionEditorScenarioActive)
            {
                FCMissionEditorLog("ERROR", "Laufendes Szenario erst beenden");
                return;
            }
            FCMissionEditorLoad(path);
            if (!string.Equals(FCMissionEditorProjectPath, path, StringComparison.OrdinalIgnoreCase))
            {
                FCMissionEditorLog("ERROR", "Gespeicherte Mission konnte nicht geoeffnet werden");
                return;
            }
            FCMissionEditorStartScenario();
        }

        private void FCMissionEditorDrawSavedMissionStatus()
        {
            if (!fcMissionEditorScenarioActive) return;
            GUILayout.Label("EIGENE MISSION AKTIV: " + fcMissionEditorProject.title, headingStyle);
            GUILayout.Label("Zugewiesene Fahrzeuge: " + fcMissionEditorProject.parking.Count,
                infoStyle);
            if (fcMissionEditorNativeAiDispatched && !fcMissionEditorNativeReturnRequested &&
                GUILayout.Button("FAHRZEUGE ZUR WACHE SCHICKEN", activeButtonStyle)) FCMissionEditorRequestReturn();
            if (fcMissionEditorNativeReturnRequested) GUILayout.Label("RUECKFAHRT LAEUFT (KI-Status im Log)", infoStyle);
            if (GUILayout.Button("EIGENE MISSION ABBRECHEN", buttonStyle)) FCMissionEditorStopScenario();
        }

        // ------------------------------------------------------
        // BREITE PREFAB-QUELLEN
        // ------------------------------------------------------
        private void FCMissionEditorAddAsset(string key, string display, string origin, GameObject source, AssetBundle bundle, string path)
        {
            if (string.IsNullOrEmpty(key) || fcMissionEditorAssets.ContainsKey(key)) return;
            fcMissionEditorAssets.Add(key, new FCMEditorAsset { key = key, display = display, origin = origin, source = source, bundle = bundle, bundlePath = path });
        }

        private static object FCMissionEditorReadMember(object target, string name)
        {
            if (target == null) return null;
            Type t = target.GetType();
            PropertyInfo p = t.GetProperty(name, FCMEditorFlags);
            if (p != null) return p.GetValue(target, null);
            FieldInfo f = t.GetField(name, FCMEditorFlags);
            return f?.GetValue(target);
        }

        private void FCMissionEditorDiscoverPrefabs()
        {
            fcMissionEditorAssets.Clear();
            fcMissionEditorScanCount = 0;
            fcMissionEditorScanBundles = 0;
            fcMissionEditorScanFailure = 0;
            try
            {
                // 1. Missionsassets, die die Spielengine bereits eingelesen hat.
                // SituationType liegt je nach Spielversion in einem anderen Namespace.
                // Deshalb den Typ zur Laufzeit finden statt einen Namespace fest einzukompilieren.
                Type missionType = AccessTools.TypeByName("SituationType");
                if (missionType == null)
                {
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            missionType = assembly.GetTypes().FirstOrDefault(t => t.Name == "SituationType");
                            if (missionType != null) break;
                        }
                        catch (ReflectionTypeLoadException ex)
                        {
                            missionType = ex.Types.FirstOrDefault(t => t != null && t.Name == "SituationType");
                            if (missionType != null) break;
                        }
                        catch { }
                    }
                }
                FieldInfo raw = missionType?.GetField("rawBundleObjects", FCMEditorFlags);
                GameObject[] missionAssets = raw?.GetValue(null) as GameObject[];
                if (missionAssets != null)
                    foreach (GameObject g in missionAssets)
                        if (g != null) FCMissionEditorAddAsset("mission:" + g.name, g.name, "Mission", g, null, null);
            }
            catch (Exception ex) { fcMissionEditorScanFailure++; FCMissionEditorLog("ASSET", "Missionsquelle: " + ex.Message); }

            try
            {
                // 2. Original-Objektliste von ObjectReplacer.
                Type replacer = AccessTools.TypeByName("ObjectReplacer");
                if (replacer == null)
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                        try { replacer = a.GetTypes().FirstOrDefault(t => t.Name == "ObjectReplacer"); if (replacer != null) break; }
                        catch { }
                object list = null;
                if (replacer != null)
                {
                    FieldInfo f = replacer.GetField("objectList", FCMEditorFlags);
                    if (f != null && f.IsStatic) list = f.GetValue(null);
                }
                if (list is IEnumerable items)
                    foreach (object o in items)
                        if (o is GameObject g && g != null)
                            FCMissionEditorAddAsset("replacement:" + g.name, g.name, "Spielobjekt", g, null, null);
            }
            catch (Exception ex) { fcMissionEditorScanFailure++; FCMissionEditorLog("ASSET", "Objektersatz: " + ex.Message); }

            try
            {
                // 3. Der Spiel-Datenbankcache (Fahrzeuge, Einsatzgegenstaende usw.).
                // Nur LESEN. Keine Aenderung an GameDatabase oder Netcode-Hashes.
                Type dbType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.GameDatabase")
                    ?? AccessTools.TypeByName("GameDatabase");
                if (dbType == null)
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                        try { dbType = assembly.GetTypes().FirstOrDefault(t => t.Name == "GameDatabase"); if (dbType != null) break; }
                        catch { }
                object database = dbType?.GetProperty("Instance", FCMEditorFlags)?.GetValue(null, null);
                object cache = FCMissionEditorReadMember(database, "gameObjectCache");
                if (cache is IEnumerable rows)
                    foreach (object row in rows)
                    {
                        GameObject prefab = row as GameObject;
                        if (prefab == null)
                            foreach (string fieldName in new[] { "gameObject", "prefab", "Prefab", "GameObject", "Object" })
                            {
                                prefab = FCMissionEditorReadMember(row, fieldName) as GameObject;
                                if (prefab != null) break;
                            }
                        if (prefab != null)
                            FCMissionEditorAddAsset("database:" + prefab.name, prefab.name, "GameDatabase", prefab, null, null);
                    }
            }
            catch (Exception ex) { fcMissionEditorScanFailure++; FCMissionEditorLog("ASSET", "GameDatabase: " + ex.Message); }

            try
            {
                // 4. Bereits geladene Unity-Prefabs aus Resources; keine Szenen-Rootobjekte.
                foreach (GameObject g in Resources.FindObjectsOfTypeAll<GameObject>())
                {
                    if (g == null || string.IsNullOrEmpty(g.name) || g.scene.IsValid()) continue;
                    if (g.GetComponentInChildren<MeshRenderer>(true) == null &&
                        g.GetComponentInChildren<SkinnedMeshRenderer>(true) == null &&
                        g.GetComponentInChildren<ParticleSystem>(true) == null) continue;
                    FCMissionEditorAddAsset("resource:" + g.name, g.name, "Geladen", g, null, null);
                }
            }
            catch (Exception ex) { fcMissionEditorScanFailure++; FCMissionEditorLog("ASSET", "Resources: " + ex.Message); }

            try
            {
                // 5. Alle Namen aus allen AKTUELL geladenen AssetBundles.
                // Die GameObjects werden einzeln erst bei Auswahl geladen.
                foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (bundle == null) continue;
                    fcMissionEditorScanBundles++;
                    try
                    {
                        foreach (string path in bundle.GetAllAssetNames())
                        {
                            string extension = Path.GetExtension(path).ToLowerInvariant();
                            if (extension != ".prefab") continue;
                            string shortName = Path.GetFileNameWithoutExtension(path);
                            FCMissionEditorAddAsset("bundle:" + bundle.name + ":" + path,
                                shortName, "Bundle: " + bundle.name, null, bundle, path);
                        }
                    }
                    catch (Exception ex) { fcMissionEditorScanFailure++; FCMissionEditorLog("ASSET", "Bundle " + bundle.name + ": " + ex.Message); }
                }
            }
            catch (Exception ex) { fcMissionEditorScanFailure++; FCMissionEditorLog("ASSET", "Bundle-Erkennung: " + ex.Message); }
            fcMissionEditorScanCount = fcMissionEditorAssets.Count;
            FCMissionEditorFilterAssets();
            // Nur bei laufender Weltbearbeitung zeichnen. Kein Dauer-Spawn beim Laden.
            if (fcMissionEditorFlying && !fcMissionEditorScenarioActive && fcMissionEditorProject.objects.Count > 0)
                FCMissionEditorRebuildVisuals();
            FCMissionEditorLog("ASSETS", fcMissionEditorScanCount + " Quellen gefunden (" + fcMissionEditorScanBundles + " Bundles, " + fcMissionEditorScanFailure + " Quellenfehler)");
        }

        private void FCMissionEditorFilterAssets()
        {
            fcMissionEditorVisibleAssets.Clear();
            string filter = fcMissionEditorAssetFilter.Trim();
            foreach (FCMEditorAsset a in fcMissionEditorAssets.Values)
            {
                if (fcMissionEditorOriginFilter != "Alle" && a.origin != fcMissionEditorOriginFilter) continue;
                if (filter.Length > 0 && a.display.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    a.origin.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                fcMissionEditorVisibleAssets.Add(a);
            }
            fcMissionEditorVisibleAssets.Sort((a, b) => string.Compare(a.display, b.display, StringComparison.OrdinalIgnoreCase));
        }

        private GameObject FCMissionEditorResolveAsset(string key)
        {
            if (!fcMissionEditorAssets.TryGetValue(key, out FCMEditorAsset asset))
            {
                // Alte XML-Dateien enthalten evtl. lediglich den Prefab-Namen.
                asset = fcMissionEditorAssets.Values.FirstOrDefault(x =>
                    string.Equals(x.display, key, StringComparison.OrdinalIgnoreCase));
                if (asset == null) return null;
            }
            if (asset.source != null) return asset.source;
            if (asset.bundle == null || string.IsNullOrEmpty(asset.bundlePath)) return null;
            try
            {
                asset.source = asset.bundle.LoadAsset<GameObject>(asset.bundlePath);
                if (asset.source == null) FCMissionEditorLog("ERROR", "Bundle-Pfad ist kein GameObject: " + asset.bundlePath);
                return asset.source;
            }
            catch (Exception ex) { FCMissionEditorLog("ERROR", "Asset laden " + asset.display + ": " + ex.Message); return null; }
        }

        private void FCMissionEditorSelectAsset(string key)
        {
            GameObject source = FCMissionEditorResolveAsset(key);
            if (source == null) { FCMissionEditorLog("ERROR", "Prefab kann nicht geladen werden: " + key); return; }
            fcMissionEditorSelectedPrefab = key;
            FCMissionEditorSetTool(1, "Prefab gewaehlt");
            FCMissionEditorLog("SELECT", "Prefab: " + source.name + " (" + key + ")");
        }

        // ------------------------------------------------------
        // REINE VISUALISIERUNG: keine Skripte oder Netcode starten
        // ------------------------------------------------------
        // Fallback statt unsichtbarer Objekte: Modell kann fehlschlagen,
        // gespeichert wird die Position aber immer und ein Platzhalter bleibt sichtbar.
        private GameObject FCMissionEditorFallbackVisual(Vector3 position, float yaw, string name)
        {
            GameObject marker = GameObject.CreatePrimitive(PrimitiveType.Cube);
            marker.name = "FC_EDITOR_FALLBACK_" + name;
            marker.layer = 2;
            marker.transform.SetPositionAndRotation(position + Vector3.up * 0.6f,
                Quaternion.Euler(0f, yaw, 0f));
            marker.transform.localScale = new Vector3(1.0f, 1.2f, 1.0f);
            Collider c = marker.GetComponent<Collider>();
            if (c != null) Destroy(c);
            Renderer r = marker.GetComponent<Renderer>();
            if (r != null) r.material.color = Color.magenta;
            return marker;
        }

        private GameObject FCMissionEditorMakeVisual(GameObject source, Vector3 position, float yaw, float scale)
        {
            GameObject root = new GameObject("FC_EDITOR_VISUAL_" + source.name);
            root.layer = 2; // Ignore Raycast; der Bodenklick bleibt moeglich.
            root.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
            root.transform.localScale = source.transform.localScale * Mathf.Max(0.01f, scale);
            int count = 0;
            fcMissionEditorVisualNodes = 0;
            try
            {
                FCMissionEditorCopyVisualHierarchy(source.transform, root.transform, ref count);
            }
            catch (Exception ex)
            {
                Destroy(root);
                throw new InvalidOperationException("3D-Vorschau konnte nicht gebaut werden: " + source.name, ex);
            }
            if (count == 0)
            {
                GameObject marker = GameObject.CreatePrimitive(PrimitiveType.Cube);
                marker.name = "Kein 3D-Mesh im Prefab";
                marker.layer = 2;
                marker.transform.SetParent(root.transform, false);
                marker.transform.localScale = new Vector3(0.75f, 0.75f, 0.75f);
                Collider c = marker.GetComponent<Collider>();
                if (c != null) Destroy(c);
                Renderer r = marker.GetComponent<Renderer>();
                if (r != null) r.material.color = Color.magenta;
            }
            return root;
        }

        private void FCMissionEditorCopyVisualHierarchy(Transform original, Transform target, ref int count)
        {
            // Harte Bremsen auch fuer leere Transform-Hierarchien!
            // Eine Grenze nur auf Mesh-Anzahl reichte nicht aus und konnte
            // bei grossen Karten-/Missionsprefabs extrem viele Objekte bauen.
            if (count >= FCMissionEditorMaxVisualMeshes ||
                fcMissionEditorVisualNodes >= FCMissionEditorMaxVisualNodes) return;
            fcMissionEditorVisualNodes++;
            MeshFilter filter = original.GetComponent<MeshFilter>();
            MeshRenderer renderer = original.GetComponent<MeshRenderer>();
            if (filter != null && filter.sharedMesh != null && renderer != null)
            {
                MeshFilter copyFilter = target.gameObject.AddComponent<MeshFilter>();
                copyFilter.sharedMesh = filter.sharedMesh;
                MeshRenderer copyRenderer = target.gameObject.AddComponent<MeshRenderer>();
                copyRenderer.sharedMaterials = renderer.sharedMaterials;
                count++;
            }
            SkinnedMeshRenderer skin = original.GetComponent<SkinnedMeshRenderer>();
            if (skin != null && skin.sharedMesh != null)
            {
                // Skinned Mesh wird als statische Vorschau dargestellt.
                MeshFilter copyFilter = target.gameObject.GetComponent<MeshFilter>();
                if (copyFilter == null) copyFilter = target.gameObject.AddComponent<MeshFilter>();
                copyFilter.sharedMesh = skin.sharedMesh;
                MeshRenderer copyRenderer = target.gameObject.GetComponent<MeshRenderer>();
                if (copyRenderer == null) copyRenderer = target.gameObject.AddComponent<MeshRenderer>();
                copyRenderer.sharedMaterials = skin.sharedMaterials;
                count++;
            }
            foreach (Transform child in original)
            {
                if (count >= FCMissionEditorMaxVisualMeshes ||
                    fcMissionEditorVisualNodes >= FCMissionEditorMaxVisualNodes) break;
                GameObject o = new GameObject(child.name);
                o.layer = 2;
                o.transform.SetParent(target, false);
                o.transform.localPosition = child.localPosition;
                o.transform.localRotation = child.localRotation;
                o.transform.localScale = child.localScale;
                FCMissionEditorCopyVisualHierarchy(child, o.transform, ref count);
            }
        }

        private void FCMissionEditorClearVisuals()
        {
            if (fcMissionEditorHoverVisual != null) Destroy(fcMissionEditorHoverVisual);
            fcMissionEditorHoverVisual = null;
            foreach (GameObject g in fcMissionEditorPlacedVisuals.Values) if (g != null) Destroy(g);
            fcMissionEditorPlacedVisuals.Clear();
            foreach (GameObject g in fcMissionEditorParkingVisuals) if (g != null) Destroy(g);
            fcMissionEditorParkingVisuals.Clear();
        }

        // Eigenes Richtungssymbol: +Z = Fahrzeugfront / Zielrichtung.
        // Gruene Pfeilspitze vorne, rotes Heck hinten; keine Collider.
        private static GameObject FCMissionEditorCreateParkingDirection(string name, bool preview)
        {
            GameObject root = new GameObject(name);
            root.layer = 2;
            FCMissionEditorMarkerPart(root.transform, "Fahrzeugflaeche", PrimitiveType.Cube,
                new Vector3(0f, 0.06f, 0f), new Vector3(1.7f, 0.10f, 3.2f), 0f,
                preview ? new Color(1f, 0.80f, 0.15f, 0.7f) : new Color(1f, 0.75f, 0.1f));
            FCMissionEditorMarkerPart(root.transform, "Vorwaertspfeil_Schaft", PrimitiveType.Cube,
                new Vector3(0f, 0.18f, 0.28f), new Vector3(0.20f, 0.13f, 1.55f), 0f, Color.green);
            FCMissionEditorMarkerPart(root.transform, "Pfeilspitze_links", PrimitiveType.Cube,
                new Vector3(-0.31f, 0.18f, 1.20f), new Vector3(0.20f, 0.13f, 0.88f), -45f, Color.green);
            FCMissionEditorMarkerPart(root.transform, "Pfeilspitze_rechts", PrimitiveType.Cube,
                new Vector3(0.31f, 0.18f, 1.20f), new Vector3(0.20f, 0.13f, 0.88f), 45f, Color.green);
            FCMissionEditorMarkerPart(root.transform, "Heck_rot", PrimitiveType.Cube,
                new Vector3(0f, 0.19f, -1.42f), new Vector3(1.40f, 0.14f, 0.24f), 0f, Color.red);
            return root;
        }

        private static void FCMissionEditorMarkerPart(Transform parent, string name, PrimitiveType type,
            Vector3 localPosition, Vector3 localScale, float rotationY, Color color)
        {
            GameObject item = GameObject.CreatePrimitive(type);
            item.name = name;
            item.layer = 2; // Ignore Raycast
            item.transform.SetParent(parent, false);
            item.transform.localPosition = localPosition;
            item.transform.localRotation = Quaternion.Euler(0f, rotationY, 0f);
            item.transform.localScale = localScale;
            Collider collider = item.GetComponent<Collider>();
            if (collider != null) UnityEngine.Object.Destroy(collider);
            Renderer renderer = item.GetComponent<Renderer>();
            if (renderer != null) renderer.material.color = color;
        }

        private void FCMissionEditorRebuildVisuals()
        {
            FCMissionEditorClearVisuals();
            foreach (FCMEditorParking p in fcMissionEditorProject.parking)
            {
                if (!p.placed) continue;
                GameObject marker = FCMissionEditorCreateParkingDirection("FC_PARK_" + p.squad, false);
                marker.transform.position = new Vector3(p.x, p.y + 0.10f, p.z);
                marker.transform.rotation = Quaternion.Euler(0f, p.yaw, 0f);
                fcMissionEditorParkingVisuals.Add(marker);
                if (p.roadPlaced)
                {
                    GameObject roadMarker = FCMissionEditorMakeRouteMarker("FC_ROAD_" + p.squad,
                        new Vector3(p.roadX, p.roadY, p.roadZ), Color.cyan, 1.0f);
                    fcMissionEditorParkingVisuals.Add(roadMarker);
                }
            }
            // Benutzerdefinierte Hallen-Wegpunkte anzeigen, damit jede Torfahrt
            // vor der Alarmierung visuell ueberprueft werden kann.
            foreach (HallSlot slot in hallConfig.slots)
            {
                if (slot?.exitPoints == null) continue;
                for (int i = 0; i < slot.exitPoints.Count; i++)
                {
                    HallExitPoint waypoint = slot.exitPoints[i];
                    GameObject visual = FCMissionEditorMakeRouteMarker(
                        "FC_HALL_EXIT_" + slot.id + "_" + (i + 1),
                        new Vector3(waypoint.x, waypoint.y, waypoint.z), Color.green, 0.75f);
                    fcMissionEditorParkingVisuals.Add(visual);
                }
            }
        }

        private static GameObject FCMissionEditorMakeRouteMarker(string name, Vector3 position,
            Color color, float scale)
        {
            GameObject marker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            marker.name = name;
            marker.layer = 2;
            marker.transform.position = position + Vector3.up * 0.75f;
            marker.transform.localScale = new Vector3(scale, scale, scale);
            Collider collider = marker.GetComponent<Collider>();
            if (collider != null) UnityEngine.Object.Destroy(collider);
            Renderer renderer = marker.GetComponent<Renderer>();
            if (renderer != null) renderer.material.color = color;
            return marker;
        }

        // ------------------------------------------------------
        // FREIFLUG / LIVE-PLATZIERUNG
        // ------------------------------------------------------
        private void FCMissionEditorUpdate()
        {
            if (!fcMissionEditorInitialized) return;
            if (fcMissionEditorScenarioActive && Time.unscaledTime >= fcMissionEditorLastAiDiag + 10f)
            {
                fcMissionEditorLastAiDiag = Time.unscaledTime;
                FCMissionEditorWatchNativeStatus();
            }
            if (!fcMissionEditorFlying) return;
            if (menuOpen) { FCMissionEditorExitFly(false); return; }
            if (Input.GetKeyDown(KeyCode.F9)) { FCMissionEditorExitFly(true); return; }
            FCMissionEditorUpdateFly();
        }

        private void FCMissionEditorEnterFly()
        {
            if (fcMissionEditorFlying) return;
            
            Camera src = Camera.main;
            if (src == null) { FCMissionEditorLog("ERROR", "Keine Spielkamera gefunden"); return; }
            GameObject o = new GameObject("FC_MissionEditor_FreeCamera");
            fcMissionEditorCamera = o.AddComponent<Camera>();
            fcMissionEditorCamera.CopyFrom(src);
            o.transform.SetPositionAndRotation(src.transform.position, src.transform.rotation);
            fcMissionEditorPreviousCamera = src;
            fcMissionEditorPreviousCameraEnabled = src.enabled;
            src.enabled = false;
            fcMissionEditorYaw = o.transform.eulerAngles.y;
            fcMissionEditorPitch = o.transform.eulerAngles.x;
            if (fcMissionEditorPitch > 180f) fcMissionEditorPitch -= 360f;
            fcMissionEditorPreviousCursorLock = Cursor.lockState;
            fcMissionEditorPreviousCursorVisible = Cursor.visible;
            fcMissionEditorFlying = true;
            fcMissionEditorHasMousePosition = false;
            fcMissionEditorMouseDragMode = true; // Freier Cursor + RMB ist robuster als Spiele-Mausfang
            fcMissionEditorPlacementArmed = false;
            fcMissionEditorCameraDragWasHeld = false;
            fcMissionEditorMouseDiagnosticFrames = 0;
            fcMissionEditorPlacementYaw = fcMissionEditorYaw;
            FCMissionEditorRebuildVisuals();
            CloseMenu();
            FCMissionEditorLog("WORLD", "Freiflug gestartet | Werkzeug=" + fcMissionEditorTool +
                " | RMB+Maus=umsehen, G=Parkvorschau, P=Parken, V=Strasse, J=Hallen-Ausfahrt, K=reset, F9=zurueck");
        }

        private void FCMissionEditorExitFly(bool returnToMenu)
        {
            if (!fcMissionEditorFlying && fcMissionEditorCamera == null) return;
            fcMissionEditorFlying = false;
            if (fcMissionEditorPreviousCamera != null)
                fcMissionEditorPreviousCamera.enabled = fcMissionEditorPreviousCameraEnabled;
            if (fcMissionEditorCamera != null) Destroy(fcMissionEditorCamera.gameObject);
            fcMissionEditorCamera = null;
            fcMissionEditorPreviousCamera = null;
            if (fcMissionEditorHoverVisual != null) Destroy(fcMissionEditorHoverVisual);
            fcMissionEditorHoverVisual = null;
            if (fcMissionEditorAimMarker != null) Destroy(fcMissionEditorAimMarker);
            fcMissionEditorAimMarker = null;
            Cursor.lockState = returnToMenu ? CursorLockMode.None : fcMissionEditorPreviousCursorLock;
            Cursor.visible = returnToMenu || fcMissionEditorPreviousCursorVisible;
            fcMissionEditorHasMousePosition = false;
            fcMissionEditorPlacementArmed = false;
            fcMissionEditorCameraDragWasHeld = false;
            // Welt nach Verlassen des Freiflugs vollständig aufräumen.
            // Alle Positionen existieren weiterhin in der XML-Projektstruktur.
            FCMissionEditorClearVisuals();
            FCMissionEditorLog("EDITOR_CLEANUP", "Freiflug beendet; alle Parkvorschauen entfernt; gespeicherte Zielkoordinaten bleiben erhalten");
            if (returnToMenu)
            {
                fcMissionEditorPageOpen = true;
                selectedTab = 1;
                OpenMenu();
            }
        }

        // Platzierung benutzt die BILDSCHIRMMITTE statt des Spielecursors.
        // Dieser wird durch CloseMenu/KeepCursorFree in Unity teils versetzt.
        // Raycast ohne eigene Preview-Objekte, optional Bodenebenen-Fallback.
        private Vector3 FCMissionEditorWorldPoint()
        {
            Camera cam = fcMissionEditorCamera;
            if (cam == null) return Vector3.zero;
            Ray ray = new Ray(cam.transform.position, cam.transform.forward);
            if (Physics.Raycast(ray, out RaycastHit hit, 2500f, ~(1 << 2), QueryTriggerInteraction.Ignore))
            {
                fcMissionEditorAimValid = true;
                return hit.point;
            }
            // Fallback: horizontale Ebene auf Y=20 (Stadtgebiet); bei
            // parallel verlaufendem Ray 30 m vor Kamera anzeigen.
            Plane plane = new Plane(Vector3.up, new Vector3(0f, 20f, 0f));
            if (plane.Raycast(ray, out float distance) && distance > 0f && distance < 2500f)
            {
                fcMissionEditorAimValid = true;
                return ray.GetPoint(distance);
            }
            fcMissionEditorAimValid = false;
            return ray.GetPoint(30f);
        }

        private void FCMissionEditorUpdateAimMarker(Vector3 point)
        {
            if (!fcMissionEditorPlacementArmed)
            {
                if (fcMissionEditorAimMarker != null) fcMissionEditorAimMarker.SetActive(false);
                return;
            }
            if (fcMissionEditorAimMarker == null)
                fcMissionEditorAimMarker = FCMissionEditorCreateParkingDirection("FC_EDITOR_AIM_PARK", true);
            fcMissionEditorAimMarker.SetActive(fcMissionEditorPlacementArmed && fcMissionEditorTool == 2);
            fcMissionEditorAimMarker.transform.position = point + Vector3.up * 0.12f;
            fcMissionEditorAimMarker.transform.rotation = Quaternion.Euler(0f, fcMissionEditorPlacementYaw, 0f);
        }

        private void FCMissionEditorUpdateFly()
        {
            Camera cam = fcMissionEditorCamera;
            if (cam == null) { FCMissionEditorExitFly(false); return; }
            // Kamera und Platzierung sind bewusst getrennte Zustaende.
            // Standard: normaler Mauszeiger, RMB halten und Maus ziehen.
            // M schaltet auf Unity-Mausfang; bei Spielen, die den Cursor pro
            // Frame freigeben, bleibt der RMB-Modus als verlässlicher Fallback.
            if (Input.GetKeyDown(KeyCode.M))
            {
                fcMissionEditorMouseDragMode = !fcMissionEditorMouseDragMode;
                fcMissionEditorHasMousePosition = false;
                fcMissionEditorCameraDragWasHeld = false;
                FCMissionEditorLog("CAMERA_MODE", fcMissionEditorMouseDragMode
                    ? "Freier Cursor: rechte Maustaste halten und Maus bewegen"
                    : "Unity-Mausfang: Maus direkt bewegen (M fuer RMB-Fallback)");
            }
            // G aktiviert die gelbe Vorschau erst auf Wunsch. Ohne aktivierte
            // Vorschau sind P, Leertaste und Klick absichtlich keine Platzierung.
            if (Input.GetKeyDown(KeyCode.G))
            {
                fcMissionEditorPlacementArmed = !fcMissionEditorPlacementArmed;
                if (!fcMissionEditorPlacementArmed && fcMissionEditorAimMarker != null)
                    fcMissionEditorAimMarker.SetActive(false);
                FCMissionEditorLogAction("PARK_PREVIEW", fcMissionEditorPlacementArmed
                    ? "AKTIV: gelbe Parkvorschau folgt dem Blick; P setzt die Position"
                    : "INAKTIV: frei umsehen, keine Platzierung moeglich");
            }
            float dx = 0f, dy = 0f;
            if (fcMissionEditorMouseDragMode)
            {
                Cursor.lockState = CursorLockMode.None;
                // Kein zweiter Betriebssystem-Mauszeiger im Freiflug. Die
                // Mausposition bleibt trotz verborgenem Cursor fuer RMB-Delta nutzbar.
                Cursor.visible = false;
                bool held = Input.GetMouseButton(1);
                Vector3 mousePos = Input.mousePosition;
                if (held && fcMissionEditorHasMousePosition && fcMissionEditorCameraDragWasHeld)
                {
                    dx = mousePos.x - fcMissionEditorLastMousePosition.x;
                    dy = mousePos.y - fcMissionEditorLastMousePosition.y;
                    // Ein fehlerhafter Cursor-Warp darf keine Kameraspruenge ausloesen.
                    if (Mathf.Abs(dx) > Screen.width * 0.35f || Mathf.Abs(dy) > Screen.height * 0.35f)
                        dx = dy = 0f;
                    dx *= 0.085f;
                    dy *= 0.085f;
                }
                fcMissionEditorLastMousePosition = mousePos;
                fcMissionEditorHasMousePosition = true;
                fcMissionEditorCameraDragWasHeld = held;
            }
            else
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                dx = Input.GetAxisRaw("Mouse X") * 2.5f;
                dy = Input.GetAxisRaw("Mouse Y") * 2.5f;
            }
            // Alternative auch ohne funktionierende Maustreiber-Achsen.
            if (Input.GetKey(KeyCode.LeftArrow)) dx -= 1.6f;
            if (Input.GetKey(KeyCode.RightArrow)) dx += 1.6f;
            if (Input.GetKey(KeyCode.UpArrow)) dy += 1.6f;
            if (Input.GetKey(KeyCode.DownArrow)) dy -= 1.6f;
            fcMissionEditorYaw = Mathf.Repeat(fcMissionEditorYaw + dx, 360f);
            fcMissionEditorPitch = Mathf.Clamp(fcMissionEditorPitch - dy, -89f, 89f);
            cam.transform.rotation = Quaternion.Euler(fcMissionEditorPitch, fcMissionEditorYaw, 0f);
            if (++fcMissionEditorMouseDiagnosticFrames % 180 == 0)
                FCMissionEditorLog("CAMERA_INPUT", "X=" + dx.ToString("F3") +
                    " Y=" + dy.ToString("F3") + " | Modus=" +
                    (fcMissionEditorMouseDragMode ? "RMB-Freicursor" : "Mausfang") +
                    " | RMB=" + Input.GetMouseButton(1) +
                    " | Vorschau=" + fcMissionEditorPlacementArmed +
                    " | Kamera=" + fcMissionEditorYaw.ToString("F1") + "/" + fcMissionEditorPitch.ToString("F1"));
            Vector3 direction = Vector3.zero;
            if (Input.GetKey(KeyCode.W)) direction += cam.transform.forward;
            if (Input.GetKey(KeyCode.S)) direction -= cam.transform.forward;
            if (Input.GetKey(KeyCode.A)) direction -= cam.transform.right;
            if (Input.GetKey(KeyCode.D)) direction += cam.transform.right;
            if (Input.GetKey(KeyCode.E)) direction += Vector3.up;
            if (Input.GetKey(KeyCode.Q)) direction -= Vector3.up;
            cam.transform.position += direction.normalized * fcMissionEditorSpeed *
                (Input.GetKey(KeyCode.LeftShift) ? 3f : 1f) * Time.unscaledDeltaTime;

            // Werkzeugwechsel auch direkt im Freiflug: GUI-Buttons koennen
            // vom Spiel abgefangen werden, Tastatur ist unabhaengig davon.
            
            if (Input.GetKeyDown(KeyCode.Alpha2)) FCMissionEditorSetTool(2, "Taste 2");
            

            // Ganz bewusst zentriertes Ziel, statt unzuverlaessige Input.mousePosition.
            Vector3 point = FCMissionEditorWorldPoint();
            fcMissionEditorAimPoint = point;
            FCMissionEditorUpdateAimMarker(point);
            if (Input.GetKeyDown(KeyCode.R))
            {
                fcMissionEditorPlacementYaw = Mathf.Repeat(fcMissionEditorPlacementYaw + 15f, 360f);
                if (fcMissionEditorHoverVisual != null)
                    fcMissionEditorHoverVisual.transform.rotation = Quaternion.Euler(0f, fcMissionEditorPlacementYaw, 0f);
            }
            if (fcMissionEditorTool == 1 && fcMissionEditorSelectedPrefab.Length > 0)
            {
                if (fcMissionEditorHoverVisual == null)
                {
                    GameObject source = FCMissionEditorResolveAsset(fcMissionEditorSelectedPrefab);
                    if (source != null)
                    {
                        if (!fcMissionEditorPreviewFailed || fcMissionEditorPreviewFailedPrefab != fcMissionEditorSelectedPrefab)
                        {
                            try
                            {
                                fcMissionEditorHoverVisual = FCMissionEditorMakeVisual(source, point, fcMissionEditorPlacementYaw, 1f);
                                fcMissionEditorPreviewFailed = false;
                            }
                            catch (Exception ex)
                            {
                                // Fehler der 3D-Vorschau DARF das Werkzeug nicht
                                // automatisch ausschalten. Platzierung bleibt moeglich.
                                fcMissionEditorPreviewFailed = true;
                                fcMissionEditorPreviewFailedPrefab = fcMissionEditorSelectedPrefab;
                                FCMissionEditorLog("PREVIEW_ERROR", ex.ToString());
                                fcMissionEditorHoverVisual = FCMissionEditorFallbackVisual(point,
                                    fcMissionEditorPlacementYaw, "Vorschau");
                            }
                        }
                    }
                }
                if (fcMissionEditorHoverVisual != null)
                {
                    fcMissionEditorHoverVisual.transform.position = point;
                    fcMissionEditorHoverVisual.transform.rotation = Quaternion.Euler(0f, fcMissionEditorPlacementYaw, 0f);
                }
            }
            else if (fcMissionEditorHoverVisual != null)
            {
                Destroy(fcMissionEditorHoverVisual);
                fcMissionEditorHoverVisual = null;
            }

            // V: expliziten STRASSENANSCHLUSS fuer die aktuell gewaehlte Einsatz-Parkflaeche setzen.
            // J: naechsten Hallen-Ausfahrpunkt (vom Fahrzeug durch das Tor zur Strasse) setzen.
            // K: Hallen-Ausfahrstrecke der gewaehlten zusaetzlichen Einheit zuruecksetzen.
            if (Input.GetKeyDown(KeyCode.V) && fcMissionEditorTool == 2 && fcMissionEditorAimValid)
            {
                FCMEditorParking chosen = fcMissionEditorProject.parking.FirstOrDefault(x => x.squad == fcMissionEditorSelectedSquad);
                if (chosen != null)
                {
                    chosen.roadPlaced = true;
                    chosen.roadX = point.x; chosen.roadY = point.y; chosen.roadZ = point.z;
                    FCMissionEditorLogAction("ROAD_POINT_SET", chosen.squad + " | Strassenanschluss=" + point);
                    FCMissionEditorSave();
                    FCMissionEditorRebuildVisuals();
                }
            }
            if (Input.GetKeyDown(KeyCode.J) && fcMissionEditorAimValid &&
                !string.IsNullOrEmpty(fcMissionEditorSelectedSquad))
            {
                HallAddExitWaypointForSquad(fcMissionEditorSelectedSquad, point);
            }
            if (Input.GetKeyDown(KeyCode.K) && !string.IsNullOrEmpty(fcMissionEditorSelectedSquad))
            {
                HallClearExitWaypointsForSquad(fcMissionEditorSelectedSquad);
            }

            // P ist die robuste Tastatur-Alternative. Leertaste zusaetzlich.
            // Mausklick funktioniert weiterhin, sofern die Spiel-UI ihn weitergibt.
            bool place = Input.GetKeyDown(KeyCode.P) || Input.GetKeyDown(KeyCode.Space) || Input.GetMouseButtonDown(0);
            if (place && !fcMissionEditorPlacementArmed)
                FCMissionEditorLogAction("PARK_BLOCKED", "Vorschau ist AUS. Mit G die Parkvorschau aktivieren.");
            if (place && fcMissionEditorPlacementArmed && Time.unscaledTime >= fcMissionEditorPlacementCooldown)
            {
                fcMissionEditorPlacementCooldown = Time.unscaledTime + 0.2f;
                if (!fcMissionEditorAimValid)
                {
                    FCMissionEditorLogAction("PLACE_BLOCKED", "Kein Boden/Ziel vor Kamera. Kamera etwas nach unten richten.");
                }
                else
                {
                    // Bei verlorener Werkzeugwahl ein eindeutig ausgewaehltes
                    // Prefab automatisch als Objektwerkzeug wiederherstellen.
                    
                    try
                    {
                        if (fcMissionEditorTool == 1) FCMissionEditorAddObject(point);
                        else if (fcMissionEditorTool == 2) FCMissionEditorAddParking(point);
                        else FCMissionEditorLogAction("PLACE_BLOCKED", "Kein Werkzeug aktiv: 1=Objekt, 2=Parkplatz");
                    }
                    catch (Exception ex) { FCMissionEditorLog("PLACE_ERROR", ex.ToString()); }
                }
            }
        }

        private void FCMissionEditorAddObject(Vector3 position)
        {
            if (fcMissionEditorSelectedPrefab.Length == 0) { FCMissionEditorLog("ERROR", "Bitte zuerst ein Prefab auswaehlen"); return; }
            GameObject source = FCMissionEditorResolveAsset(fcMissionEditorSelectedPrefab);
            if (source == null) { FCMissionEditorLog("ERROR", "Prefab-Quelle nicht geladen"); return; }
            float yaw = fcMissionEditorPlacementYaw;
            FCMEditorObject o = new FCMEditorObject { prefab = fcMissionEditorSelectedPrefab, x = position.x, y = position.y, z = position.z, yaw = yaw, scale = 1f };
            fcMissionEditorProject.objects.Add(o);
            fcMissionEditorSelectedObjectIndex = fcMissionEditorProject.objects.Count - 1;
            try { fcMissionEditorPlacedVisuals[o.id] = FCMissionEditorMakeVisual(source, position, yaw, 1f); }
            catch (Exception ex)
            {
                FCMissionEditorLog("PREVIEW_ERROR", "Platziertes Objekt " + source.name + ": " + ex);
                fcMissionEditorPlacedVisuals[o.id] = FCMissionEditorFallbackVisual(position, yaw, source.name);
            }
            FCMissionEditorLogAction("PLACE_OK", "Objekt " + source.name + " @ " + position +
                " | Gesamt=" + fcMissionEditorProject.objects.Count);
        }

        private void FCMissionEditorAddParking(Vector3 position)
        {
            string squad = (fcMissionEditorSelectedSquad ?? "").Trim();
            FCMEditorParking parking = fcMissionEditorProject.parking.FirstOrDefault(x => x.squad == squad);
            if (parking == null)
            {
                FCMissionEditorLogAction("PARK_BLOCKED", "Fahrzeug zuerst in der Einsatzliste auswaehlen: " + squad);
                return;
            }
            parking.x = position.x; parking.y = position.y; parking.z = position.z;
            parking.yaw = fcMissionEditorPlacementYaw; parking.placed = true;
            FCMissionEditorLogAction("PARK_OK", "Parkziel aktualisiert: " + squad + " @ " + position + " | Winkel=" + parking.yaw.ToString("F0"));
            // Keine Unterbrechung der Kamera: naechstes Ziel weiter anvisieren.
            FCMissionEditorRebuildVisuals();
        }

        private void FCMissionEditorDeleteProject(string path)
        {
            if (fcMissionEditorScenarioActive) { FCMissionEditorLog("DELETE_BLOCKED", "Laufenden Einsatz zuerst beenden"); return; }
            try
            {
                if (!File.Exists(path)) return;
                string backup = path + ".deleted.bak";
                File.Copy(path, backup, true);
                File.Delete(path);
                FCMissionEditorLog("DELETE_OK", "Mission geloescht (Backup: " + backup + ")");
                FCRefreshSavedMissions(true);
                fcMissionEditorDeleteConfirm = false;
            }
            catch (Exception ex) { FCMissionEditorLog("DELETE_ERROR", ex.ToString()); }
        }

        // ------------------------------------------------------
        // UNABHAENGIGES LOKALES SZENARIO
        // ------------------------------------------------------
        // Szenario startet OHNE SituationController/RePlayServerRpc. Native
        // Multiplayer-/KI-Dispatch/Objektivlogik ist damit NICHT integriert.
        private void FCMissionEditorStartScenario()
        {
            if (fcMissionEditorScenarioActive) { FCMissionEditorLog("START_BLOCKED", "Es laeuft bereits ein eigener Einsatz"); return; }
            var assigned = fcMissionEditorProject.parking.Where(p => !string.IsNullOrWhiteSpace(p.squad)).ToList();
            if (assigned.Count == 0) { FCMissionEditorLog("START_BLOCKED", "Keine Fahrzeuge ausgewaehlt"); return; }
            var missing = assigned.Where(p => !p.placed).Select(p => p.squad).ToList();
            if (missing.Count > 0) { FCMissionEditorLog("START_BLOCKED", "Parkziele fehlen: " + string.Join(", ", missing)); return; }
            SituationController controller = GetSituationController();
            if (controller == null || !controller.IsServer || controller.IsSituationActive || SituationController.IsBusy)
            { FCMissionEditorLog("START_BLOCKED", "Nur Host ohne aktive Originalmission kann Fahrzeugmission starten"); return; }
            var liveNames = FCMissionEditorGetNativeSquadNames();
            var unavailable = assigned.Where(p => !liveNames.Contains(p.squad)).Select(p => p.squad).ToList();
            if (unavailable.Count > 0) { FCMissionEditorLog("START_BLOCKED", "Fahrzeuge derzeit nicht in AIGlobal.Squads: " + string.Join(", ", unavailable)); return; }
            // Fehlende Hallenwege duerfen nicht den ganzen Einsatz verhindern.
            // Die KI-Alarmierung filtert diese Fahrzeuge gezielt heraus.
            if (!HallValidateDeparturePaths(assigned.Select(p => p.squad).ToList()))
                FCMissionEditorLog("AI_EXIT_PARTIAL", "Einsatz startet; Hallenfahrzeuge ohne gueltigen Ausfahrweg werden nicht automatisch alarmiert. Mit J einen sicheren Weg setzen.");
            FCMissionEditorSave();
            FCMissionEditorClearVisuals();
            fcMissionEditorNativeAiDispatched = false;
            fcMissionEditorNativeReturnRequested = false;
            fcMissionEditorOpenedHallGates.Clear();
            fcMissionEditorClosestGoalDistance.Clear();
            fcMissionEditorNavHintSent.Clear();
            fcMissionEditorAtScene.Clear();
            fcMissionEditorOwnedSpots.Clear();
            fcMissionEditorFireObjects.Clear();
            fcMissionEditorNativeSituation = null;
            fcMissionEditorPlaceNameSituation = null;
            fcMissionEditorPlaceNameLogged = false;
            try
            {
                fcMissionEditorScenarioRoot = new GameObject("FC_VEHICLE_MISSION_" + fcMissionEditorProject.id);
                // Der Einsatzschwerpunkt liegt bei den Parkzielen, nicht bei Weltursprung (0,0,0).
                fcMissionEditorScenarioRoot.transform.position = new Vector3(
                    assigned.Average(p => p.x), assigned.Average(p => p.y), assigned.Average(p => p.z));
                fcMissionEditorScenarioRoot.SetActive(false);
                fcMissionEditorNativeSituation = fcMissionEditorScenarioRoot.AddComponent<SituationSceneData>();
                fcMissionEditorPlaceNameSituation = fcMissionEditorNativeSituation;
                fcMissionEditorPlaceNameText = !string.IsNullOrWhiteSpace(fcMissionEditorProject.place)
                    ? fcMissionEditorProject.place.Trim()
                    : !string.IsNullOrWhiteSpace(fcMissionEditorProject.title)
                        ? fcMissionEditorProject.title.Trim() : "FireControl Einsatzort";
                FCMissionEditorLog("AI_PLACENAME_CONFIG", "PlaceName=" + fcMissionEditorPlaceNameText +
                    " | Situation=" + fcMissionEditorNativeSituation.GetInstanceID());

                int built = FCMissionEditorCreateNativeParking();
                // Eine ungueltige Ziel-Strassenanbindung darf die sicheren Teilrouten
                // nicht blockieren. Nur Fahrzeuge mit tatsaechlich erzeugtem Spot
                // werden spaeter an die native KI uebergeben.
                if (built == 0)
                {
                    FCMissionEditorLog("START_BLOCKED", "Kein einziger gueltiger nativer Einsatzparkplatz erzeugt");
                    FCMissionEditorStopScenario();
                    return;
                }
                if (built != assigned.Count)
                    FCMissionEditorLog("AI_TARGET_PARTIAL", "Nur " + built + "/" + assigned.Count +
                        " native Parkplaetze erstellt. Fahrzeuge ohne Ziel werden aus der KI-Alarmierung ausgeschlossen.");
                fcMissionEditorScenarioRoot.SetActive(true);
                ParkingSpotManager nativeManager = fcMissionEditorScenarioRoot.GetComponentInChildren<ParkingSpotManager>(true);
                int registered = nativeManager == null || nativeManager.spots == null ? 0 : nativeManager.spots.Count;
                FCMissionEditorLog("AI_PARK_READY", "Native registrierte Parkplaetze=" + registered + "/" + built);
                if (registered != built)
                {
                    FCMissionEditorLog("START_BLOCKED", "Parkmanager hat nicht alle Parkpositionen registriert");
                    FCMissionEditorStopScenario();
                    return;
                }
                fcMissionEditorScenarioActive = true;
                fcMissionEditorScenarioStarted = Time.unscaledTime;
                fcMissionEditorScenarioOutcome = "Fahrzeugmission gestartet";
                fcMissionEditorCompletedTasks.Clear();
                fcMissionEditorLastAiDiag = 0f;
                CloseMenu();
                FCMissionEditorLog("MISSION_START", "Fahrzeuge=" + string.Join(", ", assigned.Select(p => p.squad)) + "; Parkziele=" + built + "; Zentrum=" + fcMissionEditorScenarioRoot.transform.position);
                if (fcMissionEditorNativeAiRequested)
                    fcMissionEditorNativeStartRoutine = StartCoroutine(FCMissionEditorNativeAiStart());
                else FCMissionEditorLog("AI_OFF", "KI-Alarmierung vom Benutzer deaktiviert");
            }
            catch (Exception ex)
            {
                FCMissionEditorLog("MISSION_START_ERROR", ex.ToString());
                FCMissionEditorStopScenario();
            }
        }


        private void FCMissionEditorStopScenario()
        {
            if (fcMissionEditorNativeStartRoutine != null) { StopCoroutine(fcMissionEditorNativeStartRoutine); fcMissionEditorNativeStartRoutine = null; }
            if (fcMissionEditorFireRoutine != null) { StopCoroutine(fcMissionEditorFireRoutine); fcMissionEditorFireRoutine = null; }
            // Engine wieder informieren, damit die KI ihre Zuordnung aufloest.
            if (fcMissionEditorNativeAiDispatched && fcMissionEditorNativeSituation != null)
            {
                try
                {
                    var end = SituationController.OnSituationEnd;
                    if (end != null) end(fcMissionEditorNativeSituation, true);
                    FCMissionEditorLog("AI_END", "Native KI-Einsatzzuordnung beendet; Rueckfahrtstatus im Log pruefen");
                }
                catch (Exception ex) { FCMissionEditorLog("AI_END_ERROR", ex.ToString()); }
            }
            fcMissionEditorOpenedHallGates.Clear();
            fcMissionEditorAtScene.Clear();
            fcMissionEditorGongSource = null;
            fcMissionEditorNativeAiDispatched = false;
            fcMissionEditorNativeReturnRequested = false;
            fcMissionEditorNativeSituation = null;
            fcMissionEditorPlaceNameSituation = null;
            fcMissionEditorPlaceNameLogged = false;
            fcMissionEditorOwnedSpots.Clear();
            fcMissionEditorNavHintSent.Clear();
            fcMissionEditorFireObjects.Clear();
            foreach (GameObject go in fcMissionEditorScenarioObjects) if (go != null) Destroy(go);
            fcMissionEditorScenarioObjects.Clear();
            if (fcMissionEditorScenarioRoot != null) Destroy(fcMissionEditorScenarioRoot);
            fcMissionEditorScenarioRoot = null;
            if (fcMissionEditorScenarioActive) FCMissionEditorLog("SCENARIO", "Szenario beendet: " + fcMissionEditorScenarioOutcome);
            fcMissionEditorScenarioActive = false;
            fcMissionEditorCompletedTasks.Clear();
            // NICHT erneut alle Editormarker in die Stadt setzen.
            FCMissionEditorClearVisuals();
        }

        // ======================================================
        // NATIVE FEUER- UND FAHRZEUG-KI-SCHNITTSTELLEN
        // ======================================================
        private static bool FCMissionEditorIsBurningObject(Component c)
        {
            return c != null && c.GetType().FullName ==
                "com.crenetic.N2019Plugins.Fire.BurningObject";
        }

        private static bool FCMissionEditorContainsBurningObject(GameObject prefab)
        {
            if (prefab == null) return false;
            foreach (Component c in prefab.GetComponentsInChildren<Component>(true))
                if (FCMissionEditorIsBurningObject(c)) return true;
            return false;
        }

        // Ruft die originale Ignite()-Methode auf; keine Dekorationsflammen.
        private IEnumerator FCMissionEditorIgniteAfterEnable()
        {
            yield return null;
            yield return null;
            if (!fcMissionEditorScenarioActive) yield break;
            int ignited = 0;
            foreach (Component fire in fcMissionEditorFireObjects)
            {
                if (fire == null) continue;
                try
                {
                    MethodInfo ignite = fire.GetType().GetMethod("Ignite", FCMEditorFlags,
                        null, Type.EmptyTypes, null);
                    if (ignite == null)
                    {
                        FCMissionEditorLog("FIRE_ERROR", "Ignite() nicht verfuegbar bei " + fire.name);
                        continue;
                    }
                    ignite.Invoke(fire, null);
                    ignited++;
                    string fireStatus = Convert.ToString(FCMissionEditorReadMember(fire, "IsBurning"));
                    if (fireStatus == "True") fcMissionEditorFireWasBurning = true;
                    FCMissionEditorLog("FIRE_IGNITE", fire.name + " | IsBurning=" + fireStatus);
                }
                catch (Exception ex) { FCMissionEditorLog("FIRE_ERROR", fire.name + " | " + ex); }
            }
            fcMissionEditorFireIgnitionAttempted = true;
            fcMissionEditorFireIgnitionSucceeded = ignited;
            FCMissionEditorLog("FIRE_SUMMARY", ignited + "/" + fcMissionEditorFireObjects.Count +
                " BurningObjects mit nativer Ignite()-Methode angesteuert");
            fcMissionEditorFireRoutine = null;
        }

        // Original-ParkingSpot.GetNodesInternal(Enter) kehrt die gespeicherte
        // Knotenliste um und spiegelt deren lokale Ausrichtung um 180 Grad. Daher MUSS die Reihenfolge im XML/Path sein:
        // [naher Anfahrpunkt, ferner Strassenanschluss]. Die KI erhaelt dann
        // [Strassenanschluss, naher Anfahrpunkt, entrancePoint, parkPosition].
        // Niemals einen Zwischenknoten auf eine fremde Strasse verschieben.
        // Native AI: der ERSTE Einfahrknoten (nach dem Reverse()) ist der
        // Einstieg in das Strassennetz. Ist dieser weit weg, faehrt der AIDriver
        // keinen gueltigen Einsatzweg. Keine stillschweigende 300-m-Fernroute.
        // FindClosestRoad() allein verifiziert KEINE fahrbare Verbindung.
        // Die Original-KI benutzt AIRoadNetwork.FindPath() fuer die gesamte Strecke.
        // Hier wird genau diese native Pfadsuche mit dem realen Fahrzeugstandort
        // und mehreren befahrbar ausgerichteten Zielkandidaten vorab getestet.
        private bool FCMissionEditorCheckRoadApproach(FCMEditorParking item, ParkingSpot spot,
            ParkingPath enter, ParkingPath exit)
        {
            try
            {
                Type roadType = AccessTools.TypeByName("AIRoadNetwork");
                object network = roadType == null ? null : UnityEngine.Object.FindFirstObjectByType(roadType);
                MethodInfo nearest = roadType?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                    m.Name == "FindClosestRoad" && m.GetParameters().Length == 2 &&
                    m.GetParameters()[1].IsOut);
                MethodInfo nativeFindPath = roadType?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                    m.Name == "FindPath" && m.GetParameters().Length == 8);
                if (network == null || nearest == null || nativeFindPath == null || enter.nodes.Count < 2)
                {
                    FCMissionEditorLog("AI_ROUTE_UNVERIFIED", item.squad +
                        " | Strassennetz-Vorpruefung nicht verfuegbar; nativer " +
                        "ParkingSpot bleibt fuer Navi und AIManager erhalten");
                    return true;
                }

                // Das Spiel startet seine Strassensuche an der Position des
                // jeweiligen AIDriver, nicht an einer beliebigen Editorposition.
                IEnumerable squads = FCMissionEditorReadNativeSquads();
                object squad = squads == null ? null : squads.Cast<object>().FirstOrDefault(x =>
                    string.Equals(Convert.ToString(FCMissionEditorReadMember(x, "Name")),
                        item.squad, StringComparison.OrdinalIgnoreCase));
                Type helper = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.WMHelper");
                MethodInfo getVehicle = helper?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                    m.Name == "GetVehicle" && m.GetParameters().Length == 1 && squad != null &&
                    m.GetParameters()[0].ParameterType.IsInstanceOfType(squad));
                Component car = getVehicle?.Invoke(null, new object[] { squad }) as Component;
                AIDriver driver = car == null ? null : car.GetComponentInChildren<AIDriver>(true);
                if (driver == null)
                {
                    FCMissionEditorLog("AI_ROUTE_UNVERIFIED", item.squad + " | Nativer AIDriver bei Vorpruefung nicht gefunden; Ziel bleibt registriert");
                    return true;
                }
                Vector3 vehiclePosition = driver.transform.position;
                Vector3 start = vehiclePosition;
                Vector3 startDir = driver.transform.forward;
                IParkingSpot home = FCMissionEditorReadMember(driver, "homeSpot") as IParkingSpot;
                List<Node> departure = new List<Node>();
                if (home != null) home.GetNodes(ParkingPath.PathType.Exit, departure);
                if (departure.Count > 0) start = departure[departure.Count - 1].position;

                object[] fromArgs = { start, Vector3.zero };
                object fromRoad = nearest.Invoke(network, fromArgs);
                if (fromRoad == null)
                {
                    FCMissionEditorLog("AI_ROUTE_UNVERIFIED", item.squad + " | Ursprungsstrasse nicht gefunden an " + start + "; Ziel bleibt registriert");
                    return true;
                }
                // Exakt wie AIDriver.CreatePathTowardsRoad: Ist der letzte
                // Ausfahrpunkt bereits auf einer gueltigen Fahrspur, muss die
                // native Spurnummer an FindPath uebergeben werden. 0 erzwingt
                // beim selben Strassenabschnitt einen unberechtigten Abbruch.
                float nativeStartLane = 0f;
                Vector3 nativeStartDirection = startDir;
                MethodInfo validPosition = fromRoad.GetType().GetMethods(FCMEditorFlags)
                    .FirstOrDefault(m => m.Name == "IsValidPosition" && m.GetParameters().Length == 5);
                if (validPosition != null)
                {
                    object[] validArgs = { start, 2.6f, -1, 0f, 0f };
                    if (Convert.ToBoolean(validPosition.Invoke(fromRoad, validArgs)))
                    {
                        nativeStartLane = Convert.ToSingle(validArgs[4]);
                        nativeStartDirection = Vector3.zero;
                    }
                }

                // Der erste gespeicherte Enter-Knoten liegt nahe dem Parkplatz.
                // GetNodesInternal(Enter) kehrt die Liste um, also muss der
                // letzte gespeicherte Knoten auf dem Strassennetz liegen.
                Vector3 nearLocal = enter.nodes[0].position;
                List<Vector3> candidates = new List<Vector3>();
                if (item.roadPlaced)
                    candidates.Add(new Vector3(item.roadX, item.roadY, item.roadZ));
                else
                {
                    // Suche nur VOR dem Parkplatz und mit begrenztem Querversatz.
                    // Keine 300m entfernte Strasse als scheinbar gueltig akzeptieren.
                    float[] distances = { 12f, 20f, 30f, 45f, 60f };
                    float[] offsets = { 0f, -5f, 5f, -10f, 10f, -16f, 16f };
                    foreach (float d in distances)
                        foreach (float side in offsets)
                            candidates.Add(spot.transform.TransformPoint(new Vector3(side, 0f,
                                nearLocal.z - d)));
                }

                Vector3 bestRoadPosition = Vector3.zero;
                float bestScore = float.MaxValue;
                bool nativeVerified = false;
                string failure = "Kein Start-Ziel-Pfad im Original-Strassennetz";
                int attempts = 0;
                foreach (Vector3 proposed in candidates)
                {
                    object[] nearestArgs = { proposed, Vector3.zero };
                    object targetRoad = nearest.Invoke(network, nearestArgs);
                    if (targetRoad == null || !(nearestArgs[1] is Vector3 snapped)) continue;
                    float snapDistance = Vector3.Distance(proposed, snapped);
                    if (snapDistance > (item.roadPlaced ? 6f : 5f)) continue;
                    Vector3 localRoad = spot.transform.InverseTransformPoint(snapped);
                    if (localRoad.z >= nearLocal.z - 1.5f) continue;
                    Vector3 towardPark = spot.transform.TransformPoint(nearLocal) - snapped;
                    towardPark.y = 0f;
                    if (towardPark.sqrMagnitude < 9f) continue;

                    // Exakte Signatur des Originalspiels:
                    // FindPath(AIRoad, Vector3, Vector3, Vector3,
                    //          out AIRoad, out Vector3, float, float)
                    // AIDriver.CreatePathTowardsRoad() sucht die Startstrasse am
                    // letzten Exit-Node, benutzt fuer FindPath aber Info.Position.
                    object[] findArgs = { fromRoad, vehiclePosition, snapped, nativeStartDirection,
                        null, Vector3.zero, nativeStartLane, 0f };
                    attempts++;
                    object route = null;
                    try { route = nativeFindPath.Invoke(network, findArgs); }
                    catch (TargetInvocationException e)
                    {
                        failure = "Native FindPath-Ausnahme: " + (e.InnerException?.Message ?? e.Message);
                        continue;
                    }
                    if (route == null) continue;
                    object path = FCMissionEditorReadMember(route, "path");
                    if (path == null && !object.ReferenceEquals(fromRoad, findArgs[4])) continue;

                    // Kurzer, nahe gelegener und wirklich erreichbarer Einstieg.
                    float score = Vector3.Distance(snapped, spot.transform.position) +
                        snapDistance * 4f + Mathf.Abs(localRoad.x) * 0.3f;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestRoadPosition = snapped;
                        nativeVerified = true;
                    }
                }
                if (bestScore == float.MaxValue)
                {
                    // Die Vorpruefung ist KEIN Ersatz fuer den nativen AIDriver:
                    // sein Info.Road/Info.Lane kann vom per FindClosestRoad rekonstruierten
                    // Zustand abweichen. Ein False-Negative darf deshalb ein
                    // ORIGINALFAHRZEUG nicht von der Alarmierung ausschliessen.
                    // Zielanschluss weiterhin geometrisch nahe dem Parkplatz halten.
                    bool addedHallVehicle = hallSpawnNames.Values.Contains(item.squad);
                    if (addedHallVehicle &&
                        !HallValidateDeparturePaths(new List<string> { item.squad }))
                    {
                        FCMissionEditorLog("AI_ROUTE_INVALID", item.squad +
                            " | Zusatzfahrzeug ohne gueltigen Hallen-Ausfahrweg");
                        return false;
                    }
                    foreach (Vector3 proposed in candidates)
                    {
                        object[] nearestArgs = { proposed, Vector3.zero };
                        object road = nearest.Invoke(network, nearestArgs);
                        if (road == null || !(nearestArgs[1] is Vector3 snapped)) continue;
                        float gap = Vector3.Distance(proposed, snapped);
                        if (gap > 5f) continue;
                        Vector3 local = spot.transform.InverseTransformPoint(snapped);
                        if (local.z >= nearLocal.z - 1.5f) continue;
                        float score = Vector3.Distance(snapped, spot.transform.position) +
                            gap * 4f + Mathf.Abs(local.x) * 0.3f;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestRoadPosition = snapped;
                        }
                    }
                    if (bestScore == float.MaxValue)
                    {
                        // Eine fehlgeschlagene Hilfs-Suche ist kein Beweis, dass
                        // die native KI keinen Auftrag ausfuehren kann. Immer
                        // einen Ziel-ParkingSpot erzeugen, damit Squad/GOAP und
                        // Navi ueberhaupt ein Einsatz-Ziel erhalten. Der
                        // urspruengliche Enter-Pfad bleibt unberuehrt; wir
                        // behaupten ausdruecklich KEINE verifizierte Route.
                        FCMissionEditorLog("AI_ROUTE_UNVERIFIED", item.squad +
                            " | Nahe Strasse nicht gefunden. Ziel wird fuer native " +
                            "KI/Navi registriert; Original-Anfahrknoten bleiben bestehen.");
                        return true;
                    }
                    FCMissionEditorLog("AI_ROUTE_NATIVE_DEFER", item.squad +
                        " | Vorpruefung negativ (" + attempts + " Versuche), aber nativer " +
                        "AIDriver erhaelt den Auftrag und entscheidet mit seinem echten " +
                        "Info.Road/Lane-Zustand. Strasse=" + bestRoadPosition);
                }

                Vector3 localBest = spot.transform.InverseTransformPoint(bestRoadPosition);
                Vector3 travel = spot.transform.TransformPoint(nearLocal) - bestRoadPosition;
                travel.y = 0f;
                Quaternion worldTravel = Quaternion.LookRotation(travel.normalized, Vector3.up);
                Quaternion localTravel = Quaternion.Inverse(spot.transform.rotation) * worldTravel;
                enter.nodes[enter.nodes.Count - 1] = new Node(Node.Condition.None, localBest,
                    Quaternion.Euler(0f, 180f, 0f) * localTravel, 3f);
                FCMissionEditorLog(nativeVerified ? "AI_ROUTE_NATIVE_VALID" : "AI_ROUTE_NATIVE_DEFER_TARGET", item.squad +
                    (nativeVerified ? " | FindPath erfolgreich" : " | Vorpruefung nicht beweiskraeftig, native KI entscheidet") +
                    " | start=" + start + " | Zielstrasse=" + bestRoadPosition +
                    " | Kandidaten=" + candidates.Count + " | Suchlaeufe=" + attempts +
                    " | manuell=" + item.roadPlaced);
                return true;
            }
            catch (Exception ex)
            {
                FCMissionEditorLog("AI_ROUTE_INVALID", item.squad + " | " + ex);
                return false;
            }
        }

        private void FCMissionEditorLogNativeParkingRoute(FCMEditorParking item, ParkingSpot spot)
        {
            try
            {
                // Genau diese Node-Sequenz liefert das Original an die Fahrzeug-KI.
                spot.Init();
                List<Node> nodes = new List<Node>();
                spot.GetNodes(ParkingPath.PathType.Enter, nodes);
                FCMissionEditorLog("AI_ROUTE_NATIVE", item.squad + " | Knoten=" + nodes.Count +
                    " | Ziel=" + spot.transform.position + " | Blickrichtung=" + spot.transform.forward);
                for (int i = 0; i < nodes.Count; i++)
                {
                    Node node = nodes[i];
                    FCMissionEditorLog("AI_ROUTE_NODE", item.squad + " | " + (i + 1) + "/" + nodes.Count +
                        " | " + node.position + " | v=" + node.speed.ToString("F1") +
                        " m/s | Yaw=" + node.Rotation.eulerAngles.y.ToString("F0") +
                        " | Bedingung=" + node.conditions);
                }
            }
            catch (Exception ex) { FCMissionEditorLog("AI_ROUTE_NATIVE_ERROR", item.squad + " | " + ex); }
        }

        // Nur fuer ein vom Fahrzeughallen-Manager erzeugtes Fahrzeug:
        // Naechstes echtes Gateway an seiner aktuellen Garagenposition oeffnen.
        // Wir oeffnen keine Tore global und lassen die Standard-KI unberuehrt.
        private void FCMissionEditorOpenHallGate(string squadName)
        {
            if (fcMissionEditorOpenedHallGates.Contains(squadName)) return;
            try
            {
                bool addedVehicle = hallSpawnNames.Values.Contains(squadName);
                Component car = HallFindLiveVehicle(squadName);
                if (car == null) { FCMissionEditorLog("AI_HALL_WAIT", squadName + " | Fahrzeug noch nicht gefunden"); return; }
                if (fcMissionEditorGatewayType == null)
                {
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type type = null;
                        try { type = assembly.GetTypes().FirstOrDefault(t => t.Name == "Gateway" && typeof(Component).IsAssignableFrom(t)); }
                        catch (ReflectionTypeLoadException e)
                        { type = e.Types.FirstOrDefault(t => t != null && t.Name == "Gateway" && typeof(Component).IsAssignableFrom(t)); }
                        if (type != null) { fcMissionEditorGatewayType = type; break; }
                    }
                }
                if (fcMissionEditorGatewayType == null)
                { FCMissionEditorLog("AI_HALL_GATE_MISSING", squadName + " | Gateway-Klasse nicht gefunden"); return; }
                UnityEngine.Object[] candidates = UnityEngine.Object.FindObjectsByType(fcMissionEditorGatewayType, FindObjectsSortMode.None);
                Component closest = null;
                float bestDistance = 16f;
                bool nativeGate = false;
                // Der Original-ParkingSpot ordnet die Tore seinen Ausfahr-Nodes
                // zu. Das naechste Gateway kann in einer benachbarten Halle liegen
                // (TLF/LF24!); deshalb immer zuerst die native Zuordnung nutzen.
                try
                {
                    AIDriver driver = car.GetComponentInChildren<AIDriver>(true);
                    IParkingSpot home = driver == null ? null :
                        FCMissionEditorReadMember(driver, "homeSpot") as IParkingSpot;
                    if (home != null)
                    {
                        var exitNodes = new List<Node>();
                        home.GetNodes(ParkingPath.PathType.Exit, exitNodes);
                        foreach (Node n in exitNodes)
                        {
                            if (n == null || n.gate == null) continue;
                            foreach (Gateway gate in n.gate)
                            {
                                if (gate == null || !gate.gameObject.activeInHierarchy) continue;
                                float distance = Vector3.Distance(car.transform.position, gate.transform.position);
                                if (closest == null || distance < bestDistance)
                                {
                                    closest = gate;
                                    bestDistance = distance;
                                    nativeGate = true;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { FCMissionEditorLog("AI_GATE_NATIVE_ERROR", squadName + " | " + ex.Message); }
                if (!nativeGate)
                {
                    foreach (UnityEngine.Object obj in candidates)
                    {
                        Component gate = obj as Component;
                        if (gate == null || !gate.gameObject.activeInHierarchy) continue;
                        float d = Vector3.Distance(car.transform.position, gate.transform.position);
                        if (d < bestDistance) { bestDistance = d; closest = gate; }
                    }
                }
                if (closest == null)
                { FCMissionEditorLog("AI_HALL_GATE_NONE", squadName + " | kein Gateway <=16m am Fahrzeug; Fahrzeugposition=" + car.transform.position); return; }
                bool open = Convert.ToString(FCMissionEditorReadMember(closest, "IsOpen")) == "True";
                bool busy = Convert.ToString(FCMissionEditorReadMember(closest, "IsBusy")) == "True";
                if (busy) { FCMissionEditorLog("AI_HALL_GATE_WAIT", squadName + " | Tor in Bewegung"); return; }
                if (!open)
                {
                    MethodInfo change = closest.GetType().GetMethod("ChangeGateState", FCMEditorFlags, null, Type.EmptyTypes, null);
                    if (change == null) { FCMissionEditorLog("AI_HALL_GATE_ERROR", "ChangeGateState() fehlt"); return; }
                    object gateResult = change.Invoke(closest, null);
                    if (gateResult is bool changed && !changed)
                    {
                        // Das Originalspiel oeffnet mit ChangeGateState() nur
                        // automatische Gateways. NEF_OLD besitzt offenbar eine
                        // fehlende native Torreferenz (siehe Preflight-Log).
                        // Nur fuer dieses explizit gewaehlte Einsatzfahrzeug
                        // einen nichtautomatischen Torantrieb anfordern.
                        bool automatic = Convert.ToString(FCMissionEditorReadMember(closest,
                            "IsAutomaticGateway")) == "True";
                        if (squadName == "NEF_OLD" && !automatic && !busy)
                        {
                            MethodInfo force = closest.GetType().GetMethod("ForceChangeState", FCMEditorFlags,
                                null, Type.EmptyTypes, null);
                            IEnumerator sequence = force?.Invoke(closest, null) as IEnumerator;
                            if (sequence != null)
                            {
                                StartCoroutine(sequence);
                                FCMissionEditorLog("AI_GATE_FORCE_OPEN", squadName +
                                    " | nichtautomatisches Tor=" + closest.name +
                                    " | kontrollierter Original-Door-Ablauf");
                            }
                            else
                            {
                                FCMissionEditorLog("AI_HALL_GATE_ERROR", squadName +
                                    " | kein nutzbarer ForceChangeState-Ablauf");
                                return;
                            }
                        }
                        else
                        {
                            FCMissionEditorLog("AI_HALL_GATE_WAIT", squadName +
                                " | Tor hat Oeffnung verweigert (automatisch=" + automatic + ")");
                            return;
                        }
                    }
                }
                fcMissionEditorOpenedHallGates.Add(squadName);
                FCMissionEditorLog("AI_HALL_GATE_OPEN", squadName + " | Typ=" + (addedVehicle ? "Zusatz" : "Original") + " | Tor=" + closest.name +
                    " | Quelle=" + (nativeGate ? "NATIVER_AUSFAHRKNOTEN" : "NAECHSTES_GATEWAY") +
                    " | Abstand=" + bestDistance.ToString("F1") + "m | warOffen=" + open);
            }
            catch (Exception ex) { FCMissionEditorLog("AI_HALL_GATE_ERROR", squadName + " | " + ex); }
        }

        // VOR Alarmierung pruefen, ob ein FC_HALL_-Fahrzeug noch einen
        // Heimat-Parkspot vom urspruenglichen Spawnanker geerbt hat.
        // Das darf nicht erst waehrend der Fahrt gemessen werden.
        // Originalspiel: ParkingSpot.OpenGateways() dereferenziert jedes
        // Gateway-Arrayelement OHNE null-Pruefung. Defekte Szenenreferenzen
        // (z.B. nach Fahrzeug-/Hallenslot-Spawns) brechen sonst die gesamte
        // Squad-Zuweisung mitten in der foreach-Schleife ab. Nur tote Gateway-
        // Referenzen aus bestehenden Pfadknoten entfernen; gueltige Tore,
        // Wegpunkte und Alarmierungsreihenfolge bleiben unveraendert.
        private void FCMissionEditorCleanBrokenGatewayReferences()
        {
            int affectedSpots = 0;
            int removedReferences = 0;
            try
            {
                ParkingSpot[] spots = UnityEngine.Object.FindObjectsByType<ParkingSpot>(FindObjectsSortMode.None);
                foreach (ParkingSpot spot in spots)
                {
                    if (spot == null || spot.paths == null) continue;
                    bool affected = false;
                    foreach (ParkingPath path in spot.paths)
                    {
                        if (path == null || path.nodes == null) continue;
                        foreach (Node node in path.nodes)
                        {
                            if (node == null || node.gate == null) continue;
                            int oldCount = node.gate.Length;
                            if (oldCount == 0) continue;
                            var valid = node.gate.Where(g => g != null).ToArray();
                            if (valid.Length == oldCount) continue;
                            node.gate = valid.Length == 0 ? null : valid;
                            removedReferences += oldCount - valid.Length;
                            affected = true;
                        }
                    }
                    if (affected)
                    {
                        affectedSpots++;
                        FCMissionEditorLog("AI_GATE_NULL_FIX", "Spot=" + spot.name +
                            " | fehlerhafte Gateway-Referenzen entfernt; funktionierende Tore erhalten");
                    }
                }
                FCMissionEditorLog("AI_GATE_PREFLIGHT", "Parkplaetze=" + spots.Length +
                    " | bereinigt=" + affectedSpots + " | tote Gateways=" + removedReferences);
            }
            catch (Exception ex)
            {
                FCMissionEditorLog("AI_GATE_PREFLIGHT_ERROR", ex.ToString());
            }
        }

        private void FCMissionEditorValidateHallOrigins()
        {
            Type driverType = AccessTools.TypeByName("AIDriver");
            if (driverType == null) return;
            foreach (FCMEditorParking park in fcMissionEditorProject.parking)
            {
                if (!park.squad.StartsWith("FC_HALL_", StringComparison.Ordinal)) continue;
                try
                {
                    Component car = HallFindLiveVehicle(park.squad);
                    Component driver = car == null ? null : car.GetComponentInChildren(driverType, true);
                    IParkingSpot home = driver == null ? null : FCMissionEditorReadMember(driver, "homeSpot") as IParkingSpot;
                    if (car == null || home == null)
                    {
                        FCMissionEditorLog("AI_HALL_HOME_UNKNOWN", park.squad + " | Car/HomeSpot nicht lesbar");
                        continue;
                    }
                    float delta = Vector3.Distance(car.transform.position, home.parkPosition);
                    FCMissionEditorLog(delta > 8f ? "AI_HALL_HOME_MISMATCH" : "AI_HALL_HOME_OK",
                        park.squad + " | Spawn=" + car.transform.position +
                        " | HomeSpot=" + home.parkPosition + " | Abstand=" + delta.ToString("F1") + "m");
                }
                catch (Exception ex) { FCMissionEditorLog("AI_HALL_HOME_ERROR", park.squad + " | " + ex.Message); }
            }
        }

        private void FCMissionEditorTraceVehicleDistance(object squad, FCMEditorParking parking)
        {
            try
            {
                Type helper = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.WMHelper");
                MethodInfo get = helper?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                    m.Name == "GetVehicle" && m.GetParameters().Length == 1 &&
                    m.GetParameters()[0].ParameterType.IsInstanceOfType(squad));
                Component vehicle = get?.Invoke(null, new[] { squad }) as Component;
                if (vehicle == null) return;
                Vector3 goal = new Vector3(parking.x, parking.y, parking.z);
                Vector3 actual = vehicle.transform.position;
                // Darf den nativen KI-Zustand nicht ueberschreiben. Wir loggen
                // die exakten Daten, die DriveTo fuer die Erfolgserkennung benutzt.
                try
                {
                    Type driverType = AccessTools.TypeByName("AIDriver");
                    Component driver = driverType == null ? null : vehicle.GetComponentInChildren(driverType, true);
                    object info = driver == null ? null : FCMissionEditorReadMember(driver, "Info");
                    object from = info == null ? null : FCMissionEditorReadMember(info, "From");
                    object target = info == null ? null : FCMissionEditorReadMember(info, "target");
                    object drive = info == null ? null : FCMissionEditorReadMember(info, "Drive");
                    object stopped = FCMissionEditorReadMember(vehicle, "HasStopped");
                    object nodes = info == null ? null : FCMissionEditorReadMember(info, "nodes");
                    object home = driver == null ? null : FCMissionEditorReadMember(driver, "homeSpot");
                    string homePosition = home is IParkingSpot homeSpot ? homeSpot.parkPosition.ToString() : "NULL";
                    string targetPosition = target is IParkingSpot destination ? destination.parkPosition.ToString() : "NULL";
                    int remaining = nodes is ICollection collection ? collection.Count : -1;
                    // Exakte Originalbedingungen aus AINodeSensor.ApplyConditions():
                    // IsInside(Info.Position, Info.OBBSize) UND HasSameDir(Info.Direction).
                    // Spieler muss zudem mit car.HasStopped stehen.
                    if (target is IParkingSpot assignedSpot && info != null)
                    {
                        // Originaler Agent-Hinweis erzeugt auch das GPS-Ziel.
                        // Bei FC_HALL_-Fahrzeugen kann ein Besatzungswechsel
                        // NACH dem Dispatch passieren; deshalb hier nachziehen.
                        FCMissionEditorRefreshDriverNav(squad, assignedSpot, parking.squad);
                        object actualPosition = FCMissionEditorReadMember(info, "Position");
                        object bounding = FCMissionEditorReadMember(info, "OBBSize");
                        object heading = FCMissionEditorReadMember(info, "Direction");
                        if (actualPosition is Vector3 aPos && bounding is Vector3 aSize && heading is Vector3 aHeading)
                        {
                            bool inside = assignedSpot.IsInside(aPos, aSize);
                            bool headingValid = assignedSpot.HasSameDir(aHeading);
                            bool player = Convert.ToString(FCMissionEditorReadMember(info, "PlayerControlled")) == "True";
                            FCMissionEditorLog("AI_ARRIVAL_CHECK", parking.squad +
                                " | Innen=" + inside + " | RichtungOK=" + headingValid +
                                " | Player=" + player + " | HasStopped=" + stopped +
                                " | SollYaw=" + parking.yaw.ToString("F0") +
                                " | Fahrtrichtung=" + aHeading);
                        }
                    }
                    FCMissionEditorLog("AI_DRIVER_DETAIL", parking.squad +
                        " | Drive=" + drive + " | Stopped=" + stopped +
                        " | Restknoten=" + remaining +
                        " | Ziel=" + targetPosition + " | Heimat=" + homePosition +
                        " | Von=" + (from is IParkingSpot currentSpot ? currentSpot.parkPosition.ToString() : "NULL"));
                }
                catch (Exception detailError)
                {
                    FCMissionEditorLog("AI_DRIVER_DETAIL_ERROR", parking.squad + " | " + detailError.Message);
                }
                float dist2D = Vector2.Distance(new Vector2(actual.x, actual.z), new Vector2(goal.x, goal.z));
                float best;
                bool known = fcMissionEditorClosestGoalDistance.TryGetValue(parking.squad, out best);
                if (!known || dist2D < best) fcMissionEditorClosestGoalDistance[parking.squad] = best = dist2D;
                bool overshoot = best < 7f && dist2D > best + 8f;
                FCMissionEditorLog(overshoot ? "AI_OVERSHOOT" : "AI_ROUTE_DISTANCE",
                    parking.squad + " | Fahrzeug=" + actual + " | Ziel=" + goal +
                    " | Horizontal=" + dist2D.ToString("F1") + "m | BisherMinimum=" + best.ToString("F1") +
                    "m | ZielYaw=" + parking.yaw.ToString("F0") + " Grad");
            }
            catch (Exception ex) { FCMissionEditorLog("AI_ROUTE_ERROR", parking.squad + " | " + ex.Message); }
        }

        private Vector3 FCMissionEditorVehicleParkingSize(string squadName)
        {
            // Die 5x12m des Original-ParkingSpot sind fuer grosse Fahrzeuge
            // (insbesondere DLK) zu klein: IsInside() verlangt die komplette OBB.
            Vector3 vehicle = new Vector3(3.2f, 4f, 13f); // Sicherheits-Fallback
            try
            {
                IEnumerable squads = FCMissionEditorReadNativeSquads();
                object squad = squads == null ? null : squads.Cast<object>().FirstOrDefault(x =>
                    Convert.ToString(FCMissionEditorReadMember(x, "Name")) == squadName);
                Type helper = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.WMHelper");
                MethodInfo get = helper?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                    m.Name == "GetVehicle" && m.GetParameters().Length == 1 && squad != null &&
                    m.GetParameters()[0].ParameterType.IsInstanceOfType(squad));
                Component car = get?.Invoke(null, new [] { squad }) as Component;
                AIDriver driver = car == null ? null : car.GetComponentInChildren<AIDriver>(true);
                if (driver?.Info != null) vehicle = driver.Info.OBBSize;
            }
            catch (Exception ex) { FCMissionEditorLog("AI_PARK_SIZE_FALLBACK", squadName + " | " + ex.Message); }
            return new Vector3(Mathf.Clamp(vehicle.x + 2.5f, 7f, 11f), 0.1f,
                Mathf.Clamp(vehicle.z + 5.0f, 17f, 29f));
        }

        private int FCMissionEditorCreateNativeParking()
        {
            if (fcMissionEditorScenarioRoot == null || fcMissionEditorProject.parking.Count == 0) return 0;
            int created = 0;
            GameObject managerObject = new GameObject("FC_NATIVE_PARKING_" + fcMissionEditorProject.id);
            // Awake/OnEnable erst bei Aktivierung des fertigen Szenarios.
            // Somit findet ParkingSpotManager.Awake() bereits alle Kind-Parkplaetze.
            managerObject.SetActive(false);
            managerObject.transform.SetParent(fcMissionEditorScenarioRoot.transform, false);
            ParkingSpotManager manager = managerObject.AddComponent<ParkingSpotManager>();
            manager.Name = "fc_mission_" + fcMissionEditorProject.id;
            foreach (FCMEditorParking item in fcMissionEditorProject.parking)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(item.squad) || !item.placed) continue;
                    GameObject root = new GameObject("FC_AI_PARK_" + item.squad);
                    root.transform.SetParent(managerObject.transform, false);
                    root.transform.SetPositionAndRotation(
                        new Vector3(item.x, item.y, item.z), Quaternion.Euler(0f, item.yaw, 0f));
                    ParkingSpot spot = root.AddComponent<ParkingSpot>();
                    spot.vehicleType = item.squad.Trim();
                    spot.parkingSpotName = item.squad.Trim();
                    spot.spotType = ParkingSpot.SpotType.Mission;
                    Vector3 parkingSize = FCMissionEditorVehicleParkingSize(item.squad);
                    FieldInfo parkingSizeField = AccessTools.Field(typeof(ParkingSpot), "parkingspotSize");
                    parkingSizeField?.SetValue(spot, parkingSize);
                    FCMissionEditorLog("AI_PARK_SIZE", item.squad + " | Fahrzeugtoleranz=" + parkingSize +
                        " | native IsInside nutzt Fahrzeug-OBB, nicht nur den Mittelpunkt");
                    fcMissionEditorOwnedSpots.Add(spot);
                    spot.paths = new List<ParkingPath>();
                    var enter = new ParkingPath
                    {
                        type = ParkingPath.PathType.Enter,
                        startnode = ParkingPath.StartNode.Enter
                    };
                    // Reihenfolge im ParkingPath: nah -> fern, weil das Spiel
                    // beim Einfahren intern Reverse() auf die Knoten anwendet.
                    // Einfahrt zuerst auf der Strasse, dann gerade auf den Parkplatz.
                    float nearDistance = parkingSize.z / 2f + 3f;
                    float farDistance = Mathf.Max(item.entryDistance, nearDistance + 10f);
                    // Das native ParkingSpot.GetNodesInternal(Enter) klont Einfahrknoten
                    // mit mirror=true: Node.Clone() addiert dabei 180 Grad Y.
                    // Deshalb muessen die lokalen Einfahrknoten selbst 180 Grad
                    // tragen, damit die tatsaechliche Fahrtrichtung zur Parkplatzfront zeigt.
                    Quaternion nativeEnterRotation = Quaternion.Euler(0f, 180f, 0f);
                    enter.nodes.Add(new Node(Node.Condition.None,
                        new Vector3(0f, 0f, -nearDistance), nativeEnterRotation, 1.6f));
                    enter.nodes.Add(new Node(Node.Condition.None,
                        new Vector3(0f, 0f, -farDistance), nativeEnterRotation, 4.0f));
                    spot.paths.Add(enter);
                    var exit = new ParkingPath
                    {
                        type = ParkingPath.PathType.Exit,
                        startnode = ParkingPath.StartNode.Exit
                    };
                    exit.nodes.Add(new Node(Node.Condition.None,
                        new Vector3(0f, 0f, Mathf.Max(6f, item.exitDistance)),
                        Quaternion.identity, 6f));
                    spot.paths.Add(exit);
                    // Wegpunkte an das echte Strassennetz anbinden, damit auch
                    // lange Fahrzeuge (z. B. DLK) nicht neben der Route starten.
                    if (!FCMissionEditorCheckRoadApproach(item, spot, enter, exit))
                    {
                        FCMissionEditorLog("AI_ROUTE_BLOCKED", item.squad +
                            " | Keine gueltige Strassenanbindung. Keine KI-Fahrt mit ungueltigem Ziel starten.");
                        fcMissionEditorOwnedSpots.Remove(spot);
                        root.SetActive(false);
                        Destroy(root);
                        continue;
                    }
                    FCMissionEditorLogNativeParkingRoute(item, spot);
                    // Die Original-KI uebernimmt die Geschwindigkeit des letzten
                    // Einfahr-Wegpunkts auch fuer den finalen TargetReached-Knoten.
                    // 6m/s war fuer praezises Einparken zu schnell.
                    FCMissionEditorLog("AI_PARK_FINAL", item.squad + " | Ziel=" + root.transform.position +
                        " | Winkel=" + item.yaw.ToString("F0") + " | Zielgeschwindigkeit=" +
                        enter.nodes[0].speed.ToString("F1") + "m/s");
                    created++;
                    FCMissionEditorLog("AI_PARK_CREATE", item.squad + " | " + root.transform.position);
                }
                catch (Exception ex) { FCMissionEditorLog("AI_PARK_ERROR", item.squad + " | " + ex); }
            }
            // Manager ist absichtlich noch inaktiv; Awake befuellt spots erst
            // bei der Aktivierung. Diese erfolgt nach Konstruktion der Kinder.
            managerObject.SetActive(true);
            FCMissionEditorLog("AI_PARK_MANAGER", "Erstellt=" + created + " | in manager.spots=" +
                (manager.spots == null ? -1 : manager.spots.Count));
            return created;
        }

        // Originaler, sprachloser Einsatzgong; keine Announcer-Clips und damit
        // keine versehentliche doppelte Fahrzeugdisposition.
        private void FCMissionEditorPlayGong()
        {
            try
            {
                if (fcMissionEditorScenarioRoot == null) return;
                // AudioSource/AudioClip liegen in UnityEngine.AudioModule, das in
                // manchen FireControl-Projekten nicht als Compile-Referenz enthalten ist.
                // Daher keine statischen AudioModule-Typen verwenden.
                Type sourceType = Type.GetType("UnityEngine.AudioSource, UnityEngine.AudioModule")
                    ?? AccessTools.TypeByName("UnityEngine.AudioSource");
                Type clipType = Type.GetType("UnityEngine.AudioClip, UnityEngine.AudioModule")
                    ?? AccessTools.TypeByName("UnityEngine.AudioClip");
                if (sourceType == null || clipType == null)
                {
                    FCMissionEditorLog("AI_GONG_ERROR", "UnityEngine.AudioModule nicht geladen");
                    return;
                }
                if (fcMissionEditorGongSource == null)
                {
                    fcMissionEditorGongSource = fcMissionEditorScenarioRoot.AddComponent(sourceType);
                    sourceType.GetProperty("playOnAwake")?.SetValue(fcMissionEditorGongSource, false);
                    sourceType.GetProperty("spatialBlend")?.SetValue(fcMissionEditorGongSource, 0f);
                    sourceType.GetProperty("loop")?.SetValue(fcMissionEditorGongSource, false);
                    sourceType.GetProperty("volume")?.SetValue(fcMissionEditorGongSource, 0.60f);
                }
                const int sampleRate = 22050;
                const float duration = 2.8f;
                int count = (int)(sampleRate * duration);
                float[] samples = new float[count];
                // Dreiklang mit leicht metallischen Obertoenen und sanftem Ausklang.
                for (int i = 0; i < count; i++)
                {
                    double t = (double)i / sampleRate;
                    double envelope = Math.Min(1.0, t * 80.0) * Math.Exp(-1.85 * t);
                    double wave = 0.55 * Math.Sin(2.0 * Math.PI * 523.25 * t)
                                + 0.30 * Math.Sin(2.0 * Math.PI * 659.25 * t)
                                + 0.20 * Math.Sin(2.0 * Math.PI * 783.99 * t)
                                + 0.08 * Math.Sin(2.0 * Math.PI * 1569.3 * t);
                    samples[i] = (float)(wave * envelope * 0.52);
                }
                MethodInfo createClip = clipType.GetMethod("Create", new[] {
                    typeof(string), typeof(int), typeof(int), typeof(int), typeof(bool) });
                MethodInfo setData = clipType.GetMethod("SetData", new[] { typeof(float[]), typeof(int) });
                MethodInfo playAudio = sourceType.GetMethod("Play", Type.EmptyTypes);
                PropertyInfo clipProperty = sourceType.GetProperty("clip");
                if (createClip == null || setData == null || playAudio == null || clipProperty == null)
                {
                    FCMissionEditorLog("AI_GONG_ERROR", "Unity-Audio-Methoden nicht gefunden");
                    return;
                }
                object gong = createClip.Invoke(null, new object[] { "FC_Alarm_Gong_Only", count, 1, sampleRate, false });
                if (gong == null || !(bool)setData.Invoke(gong, new object[] { samples, 0 }))
                {
                    FCMissionEditorLog("AI_GONG_ERROR", "Gong-Samples konnten nicht geladen werden");
                    return;
                }
                clipProperty.SetValue(fcMissionEditorGongSource, gong);
                playAudio.Invoke(fcMissionEditorGongSource, null);
                FCMissionEditorLog("AI_GONG", "Sprachfreier Einsatzgong abgespielt");
            }
            catch (Exception ex) { FCMissionEditorLog("AI_GONG_ERROR", ex.Message); }
        }

        // Nur nachdem die ORIGINAL-KI TargetReached gesetzt hat, wird die
        // Fahrzeugkonfiguration vorsichtig stabilisiert. Kein Ziel-Teleport.
        private void FCMissionEditorKeepArrivalSignals(object squad, string name)
        {
            try
            {
                if (fcMissionEditorNativeReturnRequested) return;
                Type helper = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.WMHelper");
                MethodInfo get = helper?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                    m.Name == "GetVehicle" && m.GetParameters().Length == 1 &&
                    m.GetParameters()[0].ParameterType.IsInstanceOfType(squad));
                Component car = get?.Invoke(null, new[] { squad }) as Component;
                if (car == null) return;
                AIDriver driver = car.GetComponentInChildren<AIDriver>(true);
                if (driver?.Info == null || !driver.Info.HasState(OpenWorld.AI.AICarInfo.State.TargetReached)) return;
                bool firstArrival = fcMissionEditorAtScene.Add(name);
                MethodInfo startMotor = car.GetType().GetMethod("StartMotor", FCMEditorFlags, null, Type.EmptyTypes, null);
                try
                {
                    if (!object.Equals(FCMissionEditorReadMember(car, "EngineRunning"), true))
                        startMotor?.Invoke(car, null);
                }
                catch (Exception ex) { FCMissionEditorLog("AI_MOTOR_ERROR", name + " | " + ex.Message); }
                Type controllerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarFunctionController");
                int lights = 0;
                if (controllerType != null)
                {
                    MethodInfo setActive = controllerType.GetMethod("SetActive", new [] { typeof(string), typeof(bool) });
                    foreach (Component controller in car.GetComponentsInChildren(controllerType, true))
                    {
                        MethodInfo getNames = controller.GetType().GetMethod("GetNames", FCMEditorFlags, null, Type.EmptyTypes, null);
                        string[] names = getNames?.Invoke(controller, null) as string[];
                        if (names == null) continue;
                        foreach (string function in names)
                        {
                            if (string.IsNullOrEmpty(function) ||
                                (function.IndexOf("Blaulicht", StringComparison.OrdinalIgnoreCase) < 0 &&
                                 function.IndexOf("Frontblitzer", StringComparison.OrdinalIgnoreCase) < 0 &&
                                 function.IndexOf("Heckblaulicht", StringComparison.OrdinalIgnoreCase) < 0)) continue;
                            try { setActive?.Invoke(controller, new object[] { function, true }); lights++; }
                            catch (Exception ex) { FCMissionEditorLog("AI_LIGHT_ERROR", name + " " + function + ": " + ex.Message); }
                        }
                    }
                }
                if (firstArrival)
                    FCMissionEditorLog("AI_ARRIVED_SIGNAL", name + " | Originales TargetReached | Motor aktiv gehalten | Lichtgruppen=" + lights);
            }
            catch (Exception ex) { FCMissionEditorLog("AI_ARRIVED_SIGNAL_ERROR", name + " | " + ex.Message); }
        }

        private void FCMissionEditorWatchNativeStatus()
        {
            if (!fcMissionEditorNativeAiDispatched && fcMissionEditorFireObjects.Count == 0) return;
            try
            {
                if (fcMissionEditorNativeAiDispatched)
                {
                    Type global = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.AIGlobal");
                    IEnumerable squads = FCMissionEditorReadNativeSquads();
                    if (squads != null)
                    {
                        foreach (FCMEditorParking park in fcMissionEditorProject.parking)
                        {
                            object squad = squads.Cast<object>().FirstOrDefault(x =>
                                Convert.ToString(FCMissionEditorReadMember(x, "Name")) == park.squad);
                            if (squad == null)
                            {
                                FCMissionEditorLog("AI_STATUS", "Squad " + park.squad + " im KI-System nicht gefunden");
                                continue;
                            }
                            object situation = FCMissionEditorReadMember(squad, "Situation");
                            string currentStatus = Convert.ToString(FCMissionEditorReadMember(squad, "Status"));
                            FCMissionEditorLog("AI_STATUS", park.squad + " | Status=" +
                                currentStatus + " | Zugeordnet=" + object.ReferenceEquals(situation, fcMissionEditorNativeSituation));
                            if (park.squad.StartsWith("FC_HALL_", StringComparison.Ordinal) &&
                                currentStatus == "EmergencyCall")
                                FCMissionEditorOpenHallGate(park.squad);
                            if (currentStatus == "DriveTo")
                                FCMissionEditorTraceVehicleDistance(squad, park);
                            FCMissionEditorKeepArrivalSignals(squad, park.squad);
                        }
                    }
                }
                if (fcMissionEditorNativeReturnRequested)
                {
                    bool allReturned = FCMissionEditorAreSquadsHome();
                    FCMissionEditorLog("AI_RETURN_CHECK", allReturned
                        ? "Alle angeforderten Fahrzeuge sind wieder zu Hause"
                        : "Mindestens ein Fahrzeug ist noch zugeordnet / auf Rueckfahrt");
                    if (allReturned)
                    {
                        FCMissionEditorLog("MISSION_COMPLETED", "Rueckfahrt beendet; Szenario wird aufgeraeumt");
                        FCMissionEditorStopScenario();
                        return;
                    }
                }
                else if (fcMissionEditorNativeAiDispatched && fcMissionEditorFireIgnitionAttempted &&
                    Time.unscaledTime - fcMissionEditorScenarioStarted > 8f)
                {
                    bool hasGoals = fcMissionEditorFireWasBurning || fcMissionEditorProject.tasks.Count > 0;
                    bool goalsDone = fcMissionEditorProject.tasks.All(t => fcMissionEditorCompletedTasks.Contains(t.id)) &&
                        fcMissionEditorFireObjects.All(f => f == null ||
                        Convert.ToString(FCMissionEditorReadMember(f, "IsBurning")) == "False");
                    if (hasGoals && goalsDone) FCMissionEditorRequestReturn();
                }
                if (fcMissionEditorFireObjects.Count > 0 && Time.unscaledTime - fcMissionEditorLastFireDiag > 10f)
                {
                    fcMissionEditorLastFireDiag = Time.unscaledTime;
                    int burning = fcMissionEditorFireObjects.Count(c =>
                        c != null && Convert.ToString(FCMissionEditorReadMember(c, "IsBurning")) == "True");
                    if (burning > 0) fcMissionEditorFireWasBurning = true;
                    FCMissionEditorLog("FIRE_STATUS", burning + "/" + fcMissionEditorFireObjects.Count +
                        " native BurningObjects brennen");
                }
            }
            catch (Exception ex) { FCMissionEditorLog("DIAG_ERROR", ex.Message); }
        }

        // Holt die wirklich existierenden Fahrzeug-Kennungen aus dem Spiel.
        // Keine erfundenen LF/HLF-Aliase und keine teuren Scans pro Frame.
        private static IEnumerable FCMissionEditorReadNativeSquads()
        {
            Type type = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.AIGlobal");
            if (type == null) return null;
            try
            {
                PropertyInfo property = type.GetProperty("Squads", FCMEditorFlags);
                if (property != null) return property.GetValue(null, null) as IEnumerable;
                FieldInfo field = type.GetField("Squads", FCMEditorFlags);
                return field?.GetValue(null) as IEnumerable;
            }
            catch { return null; }
        }

        private List<string> FCMissionEditorGetNativeSquadNames()
        {
            if (Time.unscaledTime < fcMissionEditorNextSquadRefresh &&
                fcMissionEditorCachedSquads.Count > 0) return fcMissionEditorCachedSquads;
            fcMissionEditorNextSquadRefresh = Time.unscaledTime + 5f;
            List<string> names = new List<string>();
            try
            {
                IEnumerable squads = FCMissionEditorReadNativeSquads();
                if (squads == null) { FCMissionEditorLog("SQUAD_SCAN", "AIGlobal.Squads noch nicht verfuegbar"); return names; }
                foreach (object squad in squads)
                {
                    string name = Convert.ToString(FCMissionEditorReadMember(squad, "Name"));
                    if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name)) names.Add(name);
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                fcMissionEditorCachedSquads.Clear();
                fcMissionEditorCachedSquads.AddRange(names);
            }
            catch (Exception ex) { FCMissionEditorLog("SQUAD_SCAN_ERROR", ex.Message); }
            return fcMissionEditorCachedSquads;
        }

        // Originale taktische Abfahrt: AIManager.IssueCommand(..., "Departure", null).
        // Die Route zur Wache berechnet weiterhin die native GOAP-Fahrzeug-KI.
        private void FCMissionEditorRequestReturn()
        {
            if (!fcMissionEditorNativeAiDispatched || fcMissionEditorNativeSituation == null)
            {
                FCMissionEditorLog("AI_RETURN_BLOCKED", "Kein nativer Einsatz / keine disponierten Fahrzeuge");
                return;
            }
            if (fcMissionEditorNativeReturnRequested) return;
            Type aiType = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.AIManager");
            object manager = aiType == null ? null : UnityEngine.Object.FindFirstObjectByType(aiType);
            MethodInfo issue = aiType?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                m.Name == "IssueCommand" && m.GetParameters().Length == 3);
            IEnumerable squads = FCMissionEditorReadNativeSquads();
            if (manager == null || issue == null || squads == null)
            {
                FCMissionEditorLog("AI_RETURN_BLOCKED", "Native AIManager.IssueCommand oder Squads nicht erreichbar");
                return;
            }
            int sent = 0;
            foreach (object squad in squads)
            {
                if (!fcMissionEditorProject.parking.Any(p => p.squad ==
                    Convert.ToString(FCMissionEditorReadMember(squad, "Name")))) continue;
                if (!object.ReferenceEquals(FCMissionEditorReadMember(squad, "Situation"), fcMissionEditorNativeSituation)) continue;
                try
                {
                    issue.Invoke(manager, new object[] { squad, "Departure", null });
                    sent++;
                    FCMissionEditorLog("AI_RETURN_SENT", Convert.ToString(FCMissionEditorReadMember(squad, "Name")) +
                        " | Nativer Departure-Befehl angefordert");
                }
                catch (Exception ex) { FCMissionEditorLog("AI_RETURN_ERROR", ex.ToString()); }
            }
            if (sent > 0)
            {
                fcMissionEditorNativeReturnRequested = true;
                FCMissionEditorLog("AI_RETURN", "Rueckfahrtsauftraege=" + sent);
            }
            else FCMissionEditorLog("AI_RETURN_BLOCKED", "Kein Fahrzeug fuer Rueckfahrt zur Situation zugeordnet");
        }

        private bool FCMissionEditorAreSquadsHome()
        {
            IEnumerable squads = FCMissionEditorReadNativeSquads();
            if (squads == null) return false;
            int found = 0;
            foreach (FCMEditorParking park in fcMissionEditorProject.parking)
            {
                object squad = squads.Cast<object>().FirstOrDefault(x =>
                    Convert.ToString(FCMissionEditorReadMember(x, "Name")) == park.squad);
                if (squad == null) return false;
                found++;
                if (object.ReferenceEquals(FCMissionEditorReadMember(squad, "Situation"), fcMissionEditorNativeSituation))
                    return false;
            }
            return found != 0;
        }

        // Native Ausfahrt des Originalspiels unveraendert inspizieren. So kann
        // man erkennen, ob eine originale Stellplatz-Route selbst fehlerhaft
        // referenziert ist oder nur unsere neuen Hallenpfade betroffen sind.
        private void FCMissionEditorLogStationDeparturePaths(IList<string> squadNames)
        {
            try
            {
                IEnumerable squads = FCMissionEditorReadNativeSquads();
                if (squads == null) return;
                Type helper = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.WMHelper");
                foreach (string name in squadNames)
                {
                    try
                    {
                        object squad = squads.Cast<object>().FirstOrDefault(x =>
                            Convert.ToString(FCMissionEditorReadMember(x, "Name")) == name);
                        if (squad == null) continue;
                        MethodInfo get = helper?.GetMethods(FCMEditorFlags).FirstOrDefault(m =>
                            m.Name == "GetVehicle" && m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType.IsInstanceOfType(squad));
                        Component car = get?.Invoke(null, new object[] { squad }) as Component;
                        AIDriver driver = car == null ? null : car.GetComponentInChildren<AIDriver>(true);
                        // IAICarInfo stellt kein Mitglied "from" bereit. Der originale
                        // AIDriver verwaltet den Startparkplatz ueber homeSpot.
                        IParkingSpot homeSpot = driver == null ? null :
                            FCMissionEditorReadMember(driver, "homeSpot") as IParkingSpot;
                        if (homeSpot == null)
                        {
                            FCMissionEditorLog("AI_EXIT_BAD", name + " | Kein nativer Heimatparkplatz am Fahrer");
                            continue;
                        }
                        List<Node> nodes = new List<Node>();
                        homeSpot.GetNodes(ParkingPath.PathType.Exit, nodes);
                        FCMissionEditorLog("AI_EXIT_NATIVE", name + " | Punkte=" + nodes.Count +
                            " | Start=" + car.transform.position + " | Home=" + homeSpot.parkPosition);
                        for (int i = 0; i < nodes.Count; i++)
                            FCMissionEditorLog("AI_EXIT_NODE", name + " " + (i + 1) + "/" + nodes.Count +
                                " | Position=" + nodes[i].position + " | Yaw=" +
                                nodes[i].Rotation.eulerAngles.y.ToString("F0") +
                                " | Speed=" + nodes[i].speed.ToString("F1"));
                        if (nodes.Count == 0)
                            FCMissionEditorLog("AI_EXIT_BAD", name + " | Kein einziger Ausfahrknoten");
                    }
                    catch (Exception ex) { FCMissionEditorLog("AI_EXIT_ERROR", name + " | " + ex.Message); }
                }
            }
            catch (Exception ex) { FCMissionEditorLog("AI_EXIT_ERROR", ex.Message); }
        }

        // Hinweis: Der Originalcontroller verwaltet normalerweise zusaetzlich
        // einen Missionsstack und ein Skript. Dieser Adapter nutzt nur seine
        // originalen Start-/Ende-Events und garantiert daher noch keine
        // vollstaendige Missionswertung oder uebergreifende Netzwerksynchronisation.
        private IEnumerator FCMissionEditorNativeAiStart()
        {
            yield return null;
            yield return null;
            if (!fcMissionEditorScenarioActive || fcMissionEditorNativeSituation == null) yield break;
            SituationController controller = GetSituationController();
            if (controller == null || !controller.IsServer || controller.IsSituationActive || SituationController.IsBusy)
            {
                FCMissionEditorLog("AI_BLOCKED", "Nur Host ohne aktive Originalmission kann eigene Fahrzeuge anfordern");
                fcMissionEditorNativeStartRoutine = null;
                yield break;
            }
            var squadNames = fcMissionEditorProject.parking
                .Select(p => p.squad == null ? "" : p.squad.Trim())
                .Where(x => x.Length != 0).Distinct().ToList();
            if (squadNames.Count == 0) { fcMissionEditorNativeStartRoutine = null; yield break; }
            var realSquads = FCMissionEditorGetNativeSquadNames();
            var missingSquads = squadNames.Where(x => !realSquads.Contains(x)).ToList();
            if (missingSquads.Count > 0)
            {
                FCMissionEditorLog("AI_BLOCKED", "Squad-Namen nicht vorhanden: " +
                    string.Join(", ", missingSquads) + ". Genaue Fahrzeugkennung im Editor auswaehlen.");
                fcMissionEditorNativeStartRoutine = null;
                yield break;
            }
            // Nur Fahrzeuge disponieren, deren Parkspot wirklich registriert wurde.
            // Andernfalls kann Squad.AssignSituation() mit fehlendem Ziel fehlschlagen.
            var validTargets = new HashSet<string>(fcMissionEditorOwnedSpots
                .OfType<ParkingSpot>()
                .Where(spot => spot != null && !string.IsNullOrWhiteSpace(spot.parkingSpotName))
                .Select(spot => spot.parkingSpotName.Trim()), StringComparer.Ordinal);
            var excludedTarget = squadNames.Where(name => !validTargets.Contains(name)).ToList();
            if (excludedTarget.Count > 0)
            {
                squadNames.RemoveAll(name => excludedTarget.Contains(name));
                FCMissionEditorLog("AI_TARGET_SKIPPED", "Keine gueltige Ziel-Strassenanbindung fuer: " +
                    string.Join(", ", excludedTarget) +
                    ". Diese Fahrzeuge werden nicht an die KI uebergeben; Strassenanschluss mit V setzen.");
            }
            if (squadNames.Count == 0)
            {
                FCMissionEditorLog("AI_BLOCKED", "Kein Fahrzeug mit gueltigem Einsatzparkplatz vorhanden");
                fcMissionEditorNativeStartRoutine = null;
                yield break;
            }
            FCMissionEditorValidateHallOrigins();
            FCMissionEditorLogStationDeparturePaths(squadNames);
            // Nur die betroffenen Hallenfahrzeuge von der KI-Fahrt ausschliessen.
            // Alle anderen Original-/Hallenfahrzeuge koennen weiter alarmiert werden.
            var excludedDeparture = squadNames
                .Where(name => !HallValidateDeparturePaths(new List<string> { name }))
                .ToList();
            if (excludedDeparture.Count > 0)
            {
                squadNames.RemoveAll(name => excludedDeparture.Contains(name));
                FCMissionEditorLog("AI_EXIT_SKIPPED", "Keine KI-Ausfahrt fuer: " +
                    string.Join(", ", excludedDeparture) +
                    ". Einsatz laeuft mit den uebrigen Fahrzeugen; fuer diese Fahrzeuge Ausfahrt mit J setzen.");
            }
            if (squadNames.Count == 0)
            {
                FCMissionEditorLog("AI_BLOCKED", "Kein Fahrzeug mit sicher freigegebener Ausfahrt. Einsatzszenario bleibt aktiv; erst Hallenwege mit J setzen.");
                fcMissionEditorNativeStartRoutine = null;
                yield break;
            }
            FCMissionEditorCleanBrokenGatewayReferences();
            try
            {
                var callback = SituationController.OnSituationStart;
                if (callback == null)
                    FCMissionEditorLog("AI_BLOCKED", "Kein KI-Empfaenger fuer OnSituationStart vorhanden");
                else
                {
                    // Zusaetzliche Tore VOR der Alarmierung oeffnen, nicht erst beim Sensor-Kontakt.
                    foreach (string requested in squadNames)
                        FCMissionEditorOpenHallGate(requested);
                    FCMissionEditorPlayGong();
                    callback(fcMissionEditorNativeSituation, squadNames, true);
                    fcMissionEditorNativeAiDispatched = true;
                    FCMissionEditorLog("AI_DISPATCH", "Native Einsatz-KI aufgerufen: " + string.Join(", ", squadNames));
                    // Bei eigener Mission gibt es keinen originalen Sprecherclip.
                    // Den nativen Abschluss der Fahrzeug-Alarmierungsphase ausloesen.
                    try
                    {
                        Type aiType = AccessTools.TypeByName("com.crenetic.Notruf2019.AI.AIManager");
                        object manager = aiType == null ? null : UnityEngine.Object.FindFirstObjectByType(aiType);
                        MethodInfo dispatch = aiType?.GetMethod("OnAnnouncerClipPlayback", FCMEditorFlags);
                        object pending = manager == null ? null : FCMissionEditorReadMember(manager, "preparedSquads");
                        int pendingCount = pending is IDictionary dictionary ? dictionary.Count : -1;
                        FCMissionEditorLog("AI_PREPARED", "Zur Alarmierung vorbereitete Squads=" + pendingCount);
                        // AIManager.OnSituationStart() ruft OnAnnouncerClipPlayback selbst
                        // auf, falls es keinen Announcer gibt. Doppelaufruf vermeiden.
                        if (manager != null && dispatch != null && pendingCount > 0)
                        {
                            dispatch.Invoke(manager, new object[] { fcMissionEditorNativeSituation, null });
                            FCMissionEditorLog("AI_ASSIGN", "Vorbereitete Fahrzeuggruppen an native GOAP-KI uebergeben");
                        }
                    }
                    catch (Exception ex) { FCMissionEditorLog("AI_ASSIGN_ERROR", ex.ToString()); }
                }
            }
            catch (Exception ex) { FCMissionEditorLog("AI_DISPATCH_ERROR", ex.ToString()); }
            fcMissionEditorNativeStartRoutine = null;
        }

        private void FCMissionEditorCompleteTask(FCMEditorTask task, bool done)
        {
            if (done) fcMissionEditorCompletedTasks.Add(task.id);
            else fcMissionEditorCompletedTasks.Remove(task.id);
            FCMissionEditorLog("TASK", task.title + " = " + (done ? "ERLEDIGT" : "OFFEN"));
            if (fcMissionEditorScenarioActive && fcMissionEditorProject.tasks.Count > 0 &&
                fcMissionEditorProject.tasks.All(t => fcMissionEditorCompletedTasks.Contains(t.id)))
            {
                fcMissionEditorScenarioOutcome = "Alle manuellen Aufgaben erledigt";
                FCMissionEditorLog("GOAL", "Alle manuell definierten Ziele abgeschlossen nach " +
                    (Time.unscaledTime - fcMissionEditorScenarioStarted).ToString("F1") + " s");
            }
        }

        // ------------------------------------------------------
        // FIRECONTROL MENUE
        // ------------------------------------------------------
        private void FCMissionEditorOpenPage()
        {
            if (!fcMissionEditorInitialized) { FCMissionEditorLog("ERROR", "Editor nicht initialisiert"); return; }
            FCMissionEditorClearVisuals();
            fcMissionEditorPageOpen = true;
            fcMissionEditorPageScroll = Vector2.zero;
            FCMissionEditorLog("UI", "Editor geoeffnet");
        }

        private void FCMissionEditorDrawOverlay()
        {
            if (!fcMissionEditorFlying || menuOpen) return;
            float w = Mathf.Min(Screen.width - 30f, 900f);
            GUI.Box(new Rect(15f, 15f, w, 214f), "FIRE CONTROL | FAHRZEUG-PARKPLATZEDITOR " + FCMissionEditorVersion);
            GUI.Label(new Rect(24f, 42f, w - 24f, 23f), "WASD/QE: Fliegen | RMB + Maus: Umsehen | M: Kameramodus | Pfeiltasten: Blick drehen");
            GUI.Label(new Rect(24f, 65f, w - 24f, 23f), "G: Gelbe Parkvorschau EIN/AUS | P: Nur bei aktiver Vorschau setzen | R: 15 Grad | F9: Zurueck");
            GUI.Label(new Rect(24f, 90f, w - 24f, 23f), "FAHRZEUG: " + fcMissionEditorSelectedSquad + " | GELBE VORSCHAU: " + (fcMissionEditorPlacementArmed ? "AKTIV" : "AUS") + " | GRUEN=FRONT, ROT=HECK");
            GUI.Label(new Rect(24f, 115f, w - 24f, 23f), "Ziel: " + (fcMissionEditorAimValid ? fcMissionEditorAimPoint.ToString("F1") : "KEINE GUELTIGE FLAECHE") + " | Frontwinkel=" + fcMissionEditorPlacementYaw.ToString("F0") + " Grad (+Z)");
            GUI.Label(new Rect(24f, 139f, w - 24f, 23f), "Zuordnungen: " + fcMissionEditorProject.parking.Count + " | Fertige Parkziele: " + fcMissionEditorProject.parking.Count(x => x.placed) + " | " + fcMissionEditorLastAction);
            GUI.Label(new Rect(24f, 164f, w - 24f, 23f), "V: Strassenanschluss (BLAU) | J: Hallen-Ausfahrt (GRUENE Punkte der Reihe nach) | K: Hallenweg loeschen");
            GUI.Label(new Rect(24f, 187f, w - 24f, 23f), "Ausfahrt: vom Stellplatz DURCH das Tor BIS auf eine KI-Strasse. Keine erfundenen Geraden mehr.");
            GUI.Label(new Rect(Screen.width / 2f - 6, Screen.height / 2f - 12, 24f, 24f), "+");
        }


        private void FCMissionEditorDrawPage()
        {
            fcMissionEditorPageScroll = GUILayout.BeginScrollView(fcMissionEditorPageScroll);
            GUILayout.Label("FIRE CONTROL | FAHRZEUG-EINSATZEDITOR 0.9", headingStyle);
            GUILayout.Label("Mission anlegen, Fahrzeuge zuweisen, fuer jedes Fahrzeug Zielposition setzen, speichern, starten.", infoStyle);
            GUILayout.Label("STATUS: " + fcMissionEditorStatus, infoStyle);
            GUILayout.Space(10f);

            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label("1 | MISSIONSINFORMATIONEN", headingStyle);
            GUILayout.Label("Titel", infoStyle);
            fcMissionEditorProject.title = GUILayout.TextField(fcMissionEditorProject.title);
            GUILayout.Label("Einsatzart", infoStyle);
            fcMissionEditorProject.category = GUILayout.TextField(fcMissionEditorProject.category);
            GUILayout.Label("Lage / Stichwort / Informationen", infoStyle);
            fcMissionEditorProject.description = GUILayout.TextArea(fcMissionEditorProject.description, GUILayout.Height(80f));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("NEUE MISSION", buttonStyle))
            {
                if (!fcMissionEditorScenarioActive)
                {
                    fcMissionEditorProject = new FCMEditorProject();
                    fcMissionEditorProject.category = "Fahrzeugeinsatz";
                    fcMissionEditorSelectedSquad = "";
                    fcMissionEditorDeleteConfirm = false;
                    FCMissionEditorClearVisuals();
                    FCMissionEditorLog("PROJECT_NEW", "Neue leere Mission erstellt");
                }
            }
            if (GUILayout.Button("MISSION SPEICHERN", activeButtonStyle)) FCMissionEditorSave();
            if (GUILayout.Button("ZURUECK ZU EINSAETZEN", buttonStyle))
            {
                FCMissionEditorClearVisuals();
                fcMissionEditorPageOpen = false;
                FCRefreshSavedMissions(true);
                FCMissionEditorLog("EDITOR_CLOSE", "Keine Editorgeometrie in der Welt; Mission bleibt nur nach Speichern erhalten");
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
            GUILayout.Space(12f);

            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label("2 | FAHRZEUGE AUSWAEHLEN", headingStyle);
            var live = FCMissionEditorGetNativeSquadNames();
            GUILayout.Label("Verfuegbare KI-Fahrzeugkennungen: " + live.Count, infoStyle);
            if (GUILayout.Button("FAHRZEUGLISTE AKTUALISIEREN", buttonStyle))
            {
                fcMissionEditorNextSquadRefresh = 0f;
                live = FCMissionEditorGetNativeSquadNames();
                FCMissionEditorLog("FLEET_REFRESH", "Fahrzeuge erkannt=" + live.Count);
            }
            fcMissionEditorVehicleFilter = GUILayout.TextField(fcMissionEditorVehicleFilter);
            GUILayout.Label("Suche (z.B. LF24, TLF, DLK). Fahrzeug anklicken = zuweisen/abwählen.", infoStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("ALLE FAHRZEUGE HINZUFUEGEN (" + live.Count + ")", activeButtonStyle, GUILayout.Height(35f)))
            {
                int added = 0;
                foreach (string name in live)
                {
                    if (!fcMissionEditorProject.parking.Any(p => string.Equals(p.squad, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        fcMissionEditorProject.parking.Add(new FCMEditorParking { squad = name, placed = false });
                        added++;
                    }
                }
                FCMissionEditorLog("VEHICLE_ADD_ALL", "Hinzugefuegt=" + added + ", gesamt=" + fcMissionEditorProject.parking.Count);
            }
            if (GUILayout.Button("ALLE ABWAEHLEN", buttonStyle, GUILayout.Height(35f)))
            {
                fcMissionEditorProject.parking.Clear();
                fcMissionEditorSelectedSquad = "";
                FCMissionEditorClearVisuals();
                FCMissionEditorLog("VEHICLE_CLEAR", "Alle Fahrzeuge und ihre Parkzuweisungen aus diesem Projekt entfernt");
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("Ausgewaehlt: " + fcMissionEditorProject.parking.Count + " / " + live.Count + " | Mit 'Alle' werden nur aktuell vom Spiel geladene Fahrzeuge uebernommen.", infoStyle);
            int shown = 0;
            foreach (string name in live)
            {
                if (!string.IsNullOrWhiteSpace(fcMissionEditorVehicleFilter) && name.IndexOf(fcMissionEditorVehicleFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (++shown > 80) break;
                bool chosen = fcMissionEditorProject.parking.Any(p => p.squad == name);
                if (GUILayout.Button((chosen ? "[AUSGEWAEHLT - ENTFERNEN]  " : "+ HINZUFUEGEN  ") + name,
                    chosen ? activeButtonStyle : smallButtonStyle))
                {
                    if (!chosen)
                    {
                        fcMissionEditorProject.parking.Add(new FCMEditorParking { squad = name, placed = false });
                        FCMissionEditorLog("VEHICLE_ADD", name + " zugewiesen; Parkziel noch offen");
                    }
                    else
                    {
                        fcMissionEditorProject.parking.RemoveAll(p => string.Equals(p.squad, name, StringComparison.OrdinalIgnoreCase));
                        FCMissionEditorLog("VEHICLE_REMOVE", name + " abgewaehlt");
                    }
                    fcMissionEditorSelectedSquad = chosen ? "" : name;
                }
            }
            if (live.Count == 0) GUILayout.Label("Keine Fahrzeugliste verfuegbar. Spielwelt und AIManager muessen geladen sein.", infoStyle);
            GUILayout.EndVertical();
            GUILayout.Space(12f);

            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label("3 | ZIELPARKPLAETZE PRO FAHRZEUG", headingStyle);
            GUILayout.Label("Jedes Fahrzeug braucht einen eigenen Parkplatz. GRUENER PFEIL = Fahrzeugfront, ROTE MARKIERUNG = Heck. Setzen ueberschreibt das alte Ziel.", infoStyle);
            foreach (FCMEditorParking park in fcMissionEditorProject.parking.ToList())
            {
                GUILayout.BeginVertical(panelStyle);
                GUILayout.Label(park.squad + (park.placed ? " | POSITION GESETZT" : " | POSITION FEHLT"), headingStyle);
                if (park.placed) GUILayout.Label("X=" + park.x.ToString("F1") + " Y=" + park.y.ToString("F1") + " Z=" + park.z.ToString("F1") + " | Richtung=" + park.yaw.ToString("F0") + " Grad", infoStyle);
                GUILayout.Label(park.roadPlaced ? "Strassenanschluss gesetzt (BLAU): " +
                    new Vector3(park.roadX, park.roadY, park.roadZ) :
                    "Strassenanschluss: automatisch (bei ungueltiger Route im 3D-Editor V druecken)", infoStyle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(park.placed ? "PARKPLATZ IM 3D-EDITOR AENDERN" : "PARKPLATZ IM 3D-EDITOR SETZEN", activeButtonStyle, GUILayout.Height(38f)))
                {
                    fcMissionEditorSelectedSquad = park.squad;
                    FCMissionEditorBeginPlacement(2);
                }
                if (GUILayout.Button("FAHRZEUG ENTFERNEN", buttonStyle, GUILayout.Width(180f)))
                {
                    fcMissionEditorProject.parking.Remove(park);
                    FCMissionEditorClearVisuals();
                    FCMissionEditorLog("VEHICLE_REMOVE", park.squad + " entfernt");
                }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
            }
            GUILayout.Label("Fahrzeuge: " + fcMissionEditorProject.parking.Count + " | Parkziele fertig: " + fcMissionEditorProject.parking.Count(p => p.placed), infoStyle);
            GUILayout.EndVertical();
            GUILayout.Space(12f);

            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label("4 | PROJEKTE VERWALTEN", headingStyle);
            GUILayout.Label("Gespeicherte Projekte laden oder bearbeiten; Loeschen immer mit Bestaetigung.", infoStyle);
            if (GUILayout.Button("PROJEKT SPEICHERN", activeButtonStyle)) FCMissionEditorSave();
            FCRefreshSavedMissions(false);
            foreach (string path in fcMissionSavedFiles.ToList())
            {
                GUILayout.BeginHorizontal();
                string missionLabel;
                if (!fcMissionSavedLabels.TryGetValue(path, out missionLabel)) missionLabel = Path.GetFileNameWithoutExtension(path);
                GUILayout.Label(missionLabel, infoStyle);
                if (GUILayout.Button("BEARBEITEN", smallButtonStyle, GUILayout.Width(130f))) { FCMissionEditorLoad(path); fcMissionEditorDeleteConfirm = false; }
                if (GUILayout.Button("LOESCHEN", buttonStyle, GUILayout.Width(120f)))
                {
                    if (fcMissionEditorScenarioActive) FCMissionEditorLog("DELETE_BLOCKED", "Mission laeuft noch");
                    else if (fcMissionEditorDeleteConfirm && fcMissionEditorProjectFileById.ContainsKey(path))
                    {
                        FCMissionEditorDeleteProject(path);
                        if (FCMissionEditorProjectPath == path) fcMissionEditorProject = new FCMEditorProject();
                        fcMissionEditorProjectFileById.Remove(path);
                        break;
                    }
                    else
                    {
                        fcMissionEditorDeleteConfirm = true;
                        fcMissionEditorProjectFileById.Clear();
                        fcMissionEditorProjectFileById[path] = path;
                        FCMissionEditorLog("DELETE_CONFIRM", "Loeschen erneut anklicken: " + Path.GetFileName(path));
                    }
                }
                GUILayout.EndHorizontal();
            }
            if (fcMissionEditorDeleteConfirm) GUILayout.Label("LOESCHEN: Den Knopf fuer dieselbe Mission ein zweites Mal anklicken. Sicherung .deleted.bak bleibt erhalten.", infoStyle);
            GUILayout.EndVertical();
            GUILayout.Space(12f);

            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label("5 | FAHRZEUG-EINSATZ STARTEN", headingStyle);
            var missing = fcMissionEditorProject.parking.Where(p => !p.placed).Select(p => p.squad).ToList();
            GUILayout.Label(missing.Count > 0 ? "Nicht startbereit: Parkziele fehlen fuer " + string.Join(", ", missing) : "Parkziele sind vollstaendig.", infoStyle);
            GUILayout.Label("Native KI-Anfahrt wird angestossen. Echte Fahrbewegung, Wegfindung und Rueckfahrt sind erst nach Spieltest bestaetigt.", infoStyle);
            fcMissionEditorNativeAiRequested = true;
            GUILayout.Label("Fahrzeug-KI wird beim Start automatisch angefordert (Host-Modus).", infoStyle);
            if (!fcMissionEditorScenarioActive)
            {
                if (GUILayout.Button("SPEICHERN UND FAHRZEUGE ALARMIEREN", activeButtonStyle, GUILayout.Height(45f)))
                    FCMissionEditorStartScenario();
            }
            else
            {
                GUILayout.Label("Eigene Fahrzeugmission aktiv", headingStyle);
                if (GUILayout.Button("FAHRZEUGE ZUR WACHE SCHICKEN", activeButtonStyle)) FCMissionEditorRequestReturn();
                if (GUILayout.Button("MISSION BEENDEN", buttonStyle)) FCMissionEditorStopScenario();
            }
            GUILayout.Label("Protokoll: BepInEx/config/FireControl/MissionEditor.log", infoStyle);
            GUILayout.EndVertical();
            GUILayout.EndScrollView();
        }


    }
}
