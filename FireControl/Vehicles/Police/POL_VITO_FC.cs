#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8625

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using com.crenetic.Notruf2019.Game;
using com.crenetic.N2019Plugins.GameUnits;

namespace Notruf112ModMenu
{
    // Alle POL_VITO_FC-spezifischen Funktionen an einer Stelle:
    // Fahrzeugregistrierung, WheelConnection und GPS.OnEnable.
    // Das originale NEF wird nicht veraendert.
    public partial class ModMenu
    {
        // POL_VITO_FC: Spiel-Datenbank-/Netcode-Registrierung des vollstaendigen
        // NEF-basierten Prefabs aus dem bereits von FireControl geladenen Bundle.
        // Kein Austausch von NEF, POL oder anderen Prefabs.
        private bool hallVitoRegistered;
        private string hallVitoRegistrationError = "";
        private int fcVitoPreparedPrefabInstanceId;

        private static Type? FCVitoFindTypeByShortName(string shortName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? type = null;
                try
                {
                    foreach (Type candidate in assembly.GetTypes())
                        if (candidate.Name == shortName) { type = candidate; break; }
                }
                catch (ReflectionTypeLoadException ex)
                {
                    foreach (Type? candidate in ex.Types)
                        if (candidate != null && candidate.Name == shortName) { type = candidate; break; }
                }
                catch { }
                if (type != null) return type;
            }
            return null;
        }

        private bool HallEnsureVitoRegistered()
        {
            if (hallVitoRegistered && GameDatabase.Instance != null &&
                GameDatabase.Instance.FindObject("POL_VITO_FC") != null)
            {
                // Bereits vorbereitetes Prefab nicht bei jeder Hallenauswahl neu mutieren.
                GameObject existingPrefab = GameDatabase.Instance.FindObject("POL_VITO_FC");
                if (existingPrefab.GetInstanceID() == fcVitoPreparedPrefabInstanceId) return true;
                return FCVitoPreparePrefab(existingPrefab);
            }
            try
            {
                GameDatabase? database = GameDatabase.Instance;
                if (database == null) throw new InvalidOperationException("GameDatabase ist noch nicht geladen.");
                if (database.FindObject("POL_VITO_FC") != null)
                {
                    GameObject registeredPrefab = database.FindObject("POL_VITO_FC");
                    if (!FCVitoPreparePrefab(registeredPrefab))
                        throw new InvalidOperationException("Vito-Prefab konnte nicht vorbereitet werden.");
                    hallVitoRegistered = true;
                    return true;
                }
                // Das Vito-Prefab wird als EIGENSTÄNDIGES Asset verwendet.
                // Andere Fahrzeug-Prefabs (einschliesslich NEF) bleiben unberuehrt.
                if (fcVehicleBundle == null) FCLoadVehicle();

                GameObject? prefab = null;
                AssetBundle? vitoBundle = null;
                var bundles = new List<AssetBundle>();
                if (fcVehicleBundle != null) bundles.Add(fcVehicleBundle);
                foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
                    if (loaded != null && !bundles.Contains(loaded)) bundles.Add(loaded);

                foreach (AssetBundle bundle in bundles)
                {
                    foreach (string path in bundle.GetAllAssetNames())
                    {
                        if (!path.EndsWith("/pol_vito_fc.prefab", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(path, "pol_vito_fc.prefab", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(path, "pol_vito_fc", StringComparison.OrdinalIgnoreCase)) continue;
                        prefab = bundle.LoadAsset<GameObject>(path);
                        if (prefab != null) { vitoBundle = bundle; break; }
                    }
                    if (prefab == null) prefab = bundle.LoadAsset<GameObject>("POL_VITO_FC");
                    if (prefab != null) { vitoBundle = bundle; break; }
                }
                if (prefab == null || vitoBundle == null)
                    throw new InvalidOperationException("POL_VITO_FC nicht in den geladenen AssetBundles gefunden. Prefab im Unity-Bundle mit exportieren.");
                if (prefab.name != "POL_VITO_FC")
                    throw new InvalidOperationException("Der Prefab-Name muss exakt POL_VITO_FC sein; gefunden: " + prefab.name);

                // WICHTIG: Noch vor GameDatabase/SpawnCar die Referenz auf dem
                // PREFAB setzen. GPS.OnEnable laeuft bereits waehrend Instantiate,
                // deshalb ist eine nachtraegliche Korrektur am Spawn zu spaet.
                if (!FCVitoPreparePrefab(prefab))
                    throw new InvalidOperationException("Vito-Vorbereitung fehlgeschlagen; Spawn vorsorglich abgebrochen.");

                // Das importierte Fahrzeug muss die ORIGINALEN NEF-Komponenten besitzen.
                Type? networkBehaviour = AccessTools.TypeByName("Unity.Netcode.NetworkBehaviour");
                Type? networkObject = AccessTools.TypeByName("Unity.Netcode.NetworkObject");
                Type? networkManager = AccessTools.TypeByName("Unity.Netcode.NetworkManager");
                if (networkBehaviour == null || networkObject == null || networkManager == null)
                    throw new InvalidOperationException("Unity Netcode-Typen nicht gefunden.");
                Component? behaviour = prefab.GetComponent(networkBehaviour);
                Component? net = prefab.GetComponent(networkObject);
                if (behaviour == null || net == null)
                    throw new InvalidOperationException("POL_VITO_FC benoetigt NetworkObject und NetworkBehaviour aus dem originalen NEF.");
                Type? carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                if (carType == null || prefab.GetComponent(carType) == null)
                    throw new InvalidOperationException("POL_VITO_FC hat keine originale Car-Komponente.");

                // Gleiches Hash-Verfahren wie GameDatabase.PreloadObjects():
                // XXHash.Hash32(Tools.CreateHashFromName(name + '/' + bundle.name, 32))
                Type? toolsType = FCVitoFindTypeByShortName("Tools");
                MethodInfo? createHash = null;
                if (toolsType != null) createHash = AccessTools.Method(toolsType, "CreateHashFromName", new[] { typeof(string), typeof(int) });
                if (createHash == null)
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            foreach (Type candidate in assembly.GetTypes())
                            {
                                MethodInfo? method = AccessTools.Method(candidate, "CreateHashFromName", new[] { typeof(string), typeof(int) });
                                if (method != null && method.IsStatic) { createHash = method; break; }
                            }
                        }
                        catch { }
                        if (createHash != null) break;
                    }
                if (createHash == null) throw new InvalidOperationException("Game-Hashfunktion CreateHashFromName fehlt.");
                object? hashInput = createHash.Invoke(null, new object[] { "POL_VITO_FC/" + vitoBundle.name, 32 });
                Type? xxType = FCVitoFindTypeByShortName("XXHash");
                MethodInfo? hashMethod = null;
                if (xxType != null && hashInput != null)
                    foreach (MethodInfo method in xxType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                        if (method.Name == "Hash32" && method.GetParameters().Length == 1 &&
                            method.GetParameters()[0].ParameterType.IsInstanceOfType(hashInput))
                        { hashMethod = method; break; }
                if (hashMethod == null) throw new InvalidOperationException("Game-Hashfunktion XXHash.Hash32 fehlt.");
                uint hash = Convert.ToUInt32(hashMethod.Invoke(null, new[] { hashInput }));

                FieldInfo? globalHash = AccessTools.Field(networkObject, "GlobalObjectIdHash");
                if (globalHash == null)
                    throw new InvalidOperationException("NetworkObject.GlobalObjectIdHash nicht verfuegbar.");
                Type? handlerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.AssetPrefabHandler");
                if (handlerType == null) throw new InvalidOperationException("AssetPrefabHandler fehlt.");
                ConstructorInfo? ctor = handlerType.GetConstructor(new[] { typeof(GameObject), typeof(uint) });
                if (ctor == null) throw new InvalidOperationException("AssetPrefabHandler-Konstruktor fehlt.");
                object? singleton = AccessTools.Property(networkManager, "Singleton")?.GetValue(null, null);
                if (singleton == null) throw new InvalidOperationException("NetworkManager noch nicht initialisiert.");
                object? handlerRegistry = AccessTools.Property(networkManager, "PrefabHandler")?.GetValue(singleton, null);
                if (handlerRegistry == null) throw new InvalidOperationException("NetworkManager.PrefabHandler fehlt.");
                MethodInfo? addHandler = null;
                foreach (MethodInfo m in handlerRegistry.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    if (m.Name == "AddHandler" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(GameObject))
                    { addHandler = m; break; }
                if (addHandler == null) throw new InvalidOperationException("PrefabHandler.AddHandler fehlt.");

                // Alle Voraussetzungen vor der Datenbank-Mutation pruefen.
                FieldInfo? objectsField = AccessTools.Field(typeof(GameDatabase), "gameObjectCache");
                FieldInfo? handlersField = AccessTools.Field(typeof(GameDatabase), "assetPrefabHandlers");
                if (objectsField?.GetValue(database) is not IList objects ||
                    handlersField?.GetValue(database) is not IList handlers)
                    throw new InvalidOperationException("GameDatabase-Caches nicht verfuegbar.");

                object handler = ctor.Invoke(new object[] { prefab, hash });
                globalHash.SetValue(net, hash);
                AccessTools.Property(networkObject, "AutoObjectParentSync")?.SetValue(net, false, null);
                addHandler.Invoke(handlerRegistry, new[] { (object)prefab, handler });
                handlers.Add(handler);
                ((IList)database.NetworkEntities).Add(behaviour);
                objects.Add(prefab);
                hallVitoRegistered = true;
                hallVitoRegistrationError = "";
                UnityEngine.Debug.Log("[FC VITO] POL_VITO_FC registriert: hash=" + hash + ", Bundle=" + vitoBundle.name);
                return true;
            }
            catch (Exception ex)
            {
                hallVitoRegistrationError = ex.GetBaseException().Message;
                UnityEngine.Debug.LogWarning("[FC VITO] Registrierung fehlgeschlagen: " + ex);
                return false;
            }
        }

        // Nur einmal vor Instantiate: Komponenten und Referenzen am Bundle-Prefab
        // initialisieren. Weder die nativen NEF-Assets noch vorhandene POL-Fahrzeuge
        // oder bereits gespawnte Vito-Instanzen werden dabei veraendert.
        private bool FCVitoPreparePrefab(GameObject prefab)
        {
            if (prefab == null || !string.Equals(prefab.name, "POL_VITO_FC", StringComparison.Ordinal))
                return false;
            if (fcVitoPreparedPrefabInstanceId == prefab.GetInstanceID()) return true;
            if (!FCVitoBindAxlesOnPrefab(prefab) || !FCVitoBindGpsOnPrefab(prefab)) return false;
            fcVitoPreparedPrefabInstanceId = prefab.GetInstanceID();
            Debug.Log("[FC VITO READY] Eigenstaendiges Prefab fertig vorbereitet: " +
                prefab.name + " id=" + fcVitoPreparedPrefabInstanceId);
            return true;
        }

        // Das originale NEF bleibt unveraendert. Nur das eigens geladene Vito-Prefab
        // erhaelt unabhaengige Achsenobjekte mit den NEF-Fahrparametern und seinen
        // eigenen vier WheelCollidern. Wichtig: Car.CalculateTireSlips greift
        // unbedingt auf axles[0] zu (leeres Array -> IndexOutOfRangeException).
        private static bool FCVitoBindAxlesOnPrefab(GameObject vitoPrefab)
        {
            if (vitoPrefab == null || vitoPrefab.name != "POL_VITO_FC") return false;
            try
            {
                GameDatabase db = GameDatabase.Instance;
                GameObject nefPrefab = db == null ? null : db.FindObject("NEF");
                if (nefPrefab == null)
                    throw new InvalidOperationException("Original-NEF nicht in der GameDatabase gefunden (nur als Vorlage benoetigt).");

                Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                if (carType == null) throw new InvalidOperationException("Car-Klasse fehlt.");
                Component vitoCar = vitoPrefab.GetComponent(carType);
                Component nefCar = nefPrefab.GetComponent(carType);
                if (vitoCar == null || nefCar == null)
                    throw new InvalidOperationException("Car-Komponente an Vito oder NEF fehlt.");

                // Exportierte Unity-Prefabs verlieren haeufig die serialisierten
                // CarConfig-Werte. Besonders kritisch: General.mass hat im
                // leeren Standard-CarConfig den Wert 0. OnNetworkSpawn schreibt
                // diesen Wert direkt in Rigidbody.mass -> instabile Physik.
                // Daher NUR fuer POL_VITO_FC eine eigene komplette Kopie der
                // nativen NEF-CarConfig erzeugen, bevor Unity Instantiate aufruft.
                FieldInfo configField = AccessTools.Field(carType, "carConfig");
                if (configField == null)
                    throw new InvalidOperationException("Car.carConfig nicht gefunden.");
                object nativeConfig = configField.GetValue(nefCar);
                if (nativeConfig == null)
                    throw new InvalidOperationException("Original-NEF CarConfig fehlt.");
                // JsonUtility ist in UnityEngine.JSONSerializeModule ausgelagert.
                // Via Reflection bleibt die Mod ohne zusaetzlichen Compile-Verweis baubar.
                Type jsonType = FCVitoFindTypeByShortName("JsonUtility");
                if (jsonType == null)
                    throw new InvalidOperationException("UnityEngine.JsonUtility zur Laufzeit nicht gefunden.");
                MethodInfo toJson = jsonType.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(object) }, null);
                MethodInfo fromJson = jsonType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(string), typeof(Type) }, null);
                if (toJson == null || fromJson == null)
                    throw new InvalidOperationException("JsonUtility.ToJson/FromJson nicht verfuegbar.");
                string configJson = (string)toJson.Invoke(null, new object[] { nativeConfig });
                object vitoConfig = fromJson.Invoke(null, new object[] { configJson, configField.FieldType });
                if (vitoConfig == null)
                    throw new InvalidOperationException("NEF-CarConfig konnte nicht unabhaengig kopiert werden.");
                FieldInfo generalField = AccessTools.Field(configField.FieldType, "general");
                object generalConfig = generalField == null ? null : generalField.GetValue(vitoConfig);
                FieldInfo massField = generalConfig == null ? null : AccessTools.Field(generalConfig.GetType(), "mass");
                float copiedMass = massField == null ? 0f : Convert.ToSingle(massField.GetValue(generalConfig));
                if (float.IsNaN(copiedMass) || float.IsInfinity(copiedMass) || copiedMass < 100f)
                    throw new InvalidOperationException("Ungueltige kopierte NEF-Fahrzeugmasse: " + copiedMass + " kg. Registrierung gestoppt.");
                configField.SetValue(vitoCar, vitoConfig);
                Debug.Log("[FC VITO PHYSICS] Eigenstaendige NEF-CarConfig kopiert: mass=" + copiedMass +
                    " kg; native NEF unveraendert; Vito-Rigidbody wird beim Spawn korrekt konfiguriert.");

                FieldInfo axlesField = AccessTools.Field(carType, "axles");
                if (axlesField == null) throw new InvalidOperationException("Car.axles nicht gefunden.");
                Array sourceAxles = axlesField.GetValue(nefCar) as Array;
                if (sourceAxles == null || sourceAxles.Length < 2)
                    throw new InvalidOperationException("Original-NEF besitzt keine vollstaendige Achsenkonfiguration.");

                Type axleType = axlesField.FieldType.GetElementType();
                if (axleType == null) throw new InvalidOperationException("Axle-Typ fehlt.");
                FieldInfo leftField = AccessTools.Field(axleType, "leftWheel");
                FieldInfo rightField = AccessTools.Field(axleType, "rightWheel");
                FieldInfo frontField = AccessTools.Field(axleType, "isFront");
                MethodInfo clone = AccessTools.Method(typeof(object), "MemberwiseClone");
                if (leftField == null || rightField == null || frontField == null || clone == null)
                    throw new InvalidOperationException("Axle-Referenzfelder fehlen.");

                Transform wheelRoot = vitoPrefab.transform.Find("Wheels");
                if (wheelRoot == null) throw new InvalidOperationException("Wheels-Hierarchy im Vito fehlt.");
                Component GetCollider(string name)
                {
                    Transform child = wheelRoot.Find(name);
                    Component result = child == null ? null : child.GetComponent(leftField.FieldType);
                    if (result == null) throw new InvalidOperationException("WheelCollider fehlt: Wheels/" + name);
                    return result;
                }
                Component frontLeft = GetCollider("Wheel_LF");
                Component frontRight = GetCollider("Wheel_RF");
                Component rearLeft = GetCollider("Wheel_LB");
                Component rearRight = GetCollider("Wheel_RB");

                Array newAxles = Array.CreateInstance(axleType, sourceAxles.Length);
                bool hasFront = false, hasRear = false;
                for (int i = 0; i < sourceAxles.Length; i++)
                {
                    object sourceAxle = sourceAxles.GetValue(i);
                    if (sourceAxle == null) throw new InvalidOperationException("NEF-Achse " + i + " ist leer.");
                    // Kopiert Fahrwerksparameter, erzeugt aber eine eigene Achseninstanz.
                    object vitoAxle = clone.Invoke(sourceAxle, null);
                    bool isFront = (bool)frontField.GetValue(sourceAxle);
                    if (isFront) hasFront = true; else hasRear = true;
                    leftField.SetValue(vitoAxle, isFront ? frontLeft : rearLeft);
                    rightField.SetValue(vitoAxle, isFront ? frontRight : rearRight);
                    newAxles.SetValue(vitoAxle, i);
                }
                if (!hasFront || !hasRear)
                    throw new InvalidOperationException("NEF-Achsen enthalten keine getrennte Vorder-/Hinterachse.");

                // Fehlende Referenzen der kopierten Visuals und Sitze auf Vito-eigene
                // Objekte korrigieren. Das NEF-Prefab wird nur gelesen.
                FCVitoRepairVisualWheels(vitoPrefab);
                FCVitoRepairSeats(vitoPrefab, nefPrefab);
                // Exportierte Interaktions-, IK- und Kollisionskonfiguration
                // vor allen Awake/Start-Aufrufen aus dem Original-NEF reparieren.
                // Diese Komfort-/Optikfixes duerfen die bereits funktionierende
                // Fahrzeugregistrierung niemals abbrechen.
                FCVitoTryOptionalPatch("Avatar-Animation", () => FCVitoRestoreAvatarInteractions(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Tuer-Collider", () => FCVitoRestoreSeatColliderToggles(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("KI-Kollision", () => FCVitoPrepareNativeTrafficCollision(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Bremsspuren", () => FCVitoPrepareSkidmarkers(vitoPrefab));
                // KEINE pauschale Uebernahme von MultiInteraction/Gate/CarLight:
                // Ihre serialisierten Zustands- und Objektverweise duerfen nicht
                // aus einem anderen Fahrzeug-Prefab ueberschrieben werden.
                // Die funktionierenden Vito-eigenen Komponenten bleiben erhalten.
                FCVitoRepairOnlyMissingNativeReferences(vitoPrefab, nefPrefab);
                FCVitoRepairCabinDoorInteraction(vitoPrefab, nefPrefab);
                FCVitoBindNativeGateAlignment(vitoPrefab, nefPrefab);
                FCVitoBindDoorProxies(vitoPrefab);
                FCVitoBindNativeCarReferences(vitoPrefab, nefPrefab);
                FCVitoRestoreNativeLightCurves(vitoPrefab, nefPrefab);
                FCVitoTryOptionalPatch("Ruecklichtfarben", () => FCVitoRestoreNativeLightProperties(vitoPrefab, nefPrefab));
                FCVitoFixRearLightGroups(vitoPrefab, nefPrefab);
                // Diagnosebestaetigte AssetBundle-Verluste: Namen statt Referenzen korrigieren.
                // Muss VOR Instantiate laufen, weil CarLightController.Awake die Gruppen cached.
                FCVitoRestoreNativeDoorClipNamesAndLightTypes(vitoPrefab, nefPrefab);
                // Kleine Nacharbeiten: ausschliesslich Vito-eigene Referenzen VOR Awake.
                // Jeder Fix ist isoliert; die bereits funktionierenden Fahrzeugteile
                // (Gates, Motor, Sitze, Radphysik, Netzwerk) bleiben unangetastet.
                FCVitoTryOptionalPatch("Gruene Umrisse", () => FCVitoRestoreInteractionHighlights(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Tacho/Navi", () => FCVitoRestoreCockpitUI(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Lenkradachse", () => FCVitoRestoreNativeSteering(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Blaulicht-Umgebung", () => FCVitoRestoreNativeBlueLightSource(vitoPrefab, nefPrefab));
                // Zusätzliche Komfortfunktionen VOR Awake/Start wiederherstellen.
                FCVitoTryOptionalPatch("Originale Cockpit-Tasten", () => FCVitoRestorePanelBindings(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Third-Person-Zoom", () => FCVitoImproveCarCamera(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Einsatzfahrzeug-KI", () => FCVitoRestoreEmergencyMode(vitoPrefab, nefPrefab));
                FCVitoTryOptionalPatch("Einstiegs-Geometrie", () => FCVitoLogSeatEntranceGeometry(vitoPrefab, nefPrefab));
                FCVitoInspectNative(vitoPrefab, nefPrefab, "PREFAB");

                // Car.OnNetworkSpawn initialisiert diese neuen Achsen wie beim Original.
                axlesField.SetValue(vitoCar, newAxles);
                Debug.Log("[FC VITO AXLES] " + newAxles.Length + " NEF-Achsen als eigene Kopien an Vito-WheelCollider gebunden.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError("[FC VITO AXLES] Achsenbindung fehlgeschlagen: " + ex);
                return false;
            }
        }

        // Der exportierte Vito hat seine LOD-Meshes schon mit einem lokalen
        // Positionsoffset unter Visuals/Wheel_*. Wenn WheelConnection nur den
        // Gruppen-Transform bewegt, addiert sich dieser Offset zweimal.
        // Darum die drei eigentlichen Rad-Meshes als visual[] eintragen.
        private static void FCVitoRepairVisualWheels(GameObject vito)
        {
            if (vito == null) return;
            Type type = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.WheelConnection");
            FieldInfo field = type == null ? null : AccessTools.Field(type, "visual");
            if (type == null || field == null)
            {
                Debug.LogError("[FC VITO WHEELS] WheelConnection.visual nicht gefunden.");
                return;
            }
            foreach (string wheel in new[] { "Wheel_VL", "Wheel_VR", "Wheel_HL", "Wheel_HR" })
            {
                Transform group = vito.transform.Find("Visuals/" + wheel);
                if (group == null) { Debug.LogError("[FC VITO WHEELS] Radgruppe fehlt: " + wheel); continue; }
                Component connection = group.GetComponent(type);
                if (connection == null) continue;
                var targets = new List<Transform>();
                foreach (Transform child in group)
                {
                    if (child.name.IndexOf("LOD", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        child.GetComponent<MeshFilter>() != null)
                        targets.Add(child);
                }
                if (targets.Count == 0)
                {
                    Debug.LogError("[FC VITO WHEELS] Keine LOD-Meshes in " + wheel);
                    continue;
                }
                field.SetValue(connection, targets.ToArray());
                Debug.Log("[FC VITO WHEELS] " + wheel + ": " + targets.Count +
                    " Mesh-Transforms direkt zugeordnet (keine doppelte Position).");
            }
        }

        // Die Interaktionsdaten am NEF sind im Original korrekt serialisiert.
        // Nur primitive Sitz-Parameter und Interaktions-Layer auf der
        // eigenstaendigen Vito-Kopie synchronisieren; keine Originalobjekte
        // oder Referenzen auf Originaltransforms uebernehmen.
        private static void FCVitoRepairSeats(GameObject vito, GameObject nef)
        {
            if (vito == null || nef == null) return;
            Type carSeat = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarSeat");
            Type seat = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
            if (carSeat == null || seat == null) return;
            int repaired = 0;
            foreach (string path in new[] { "Seats/Driver/Driver_Seat", "Seats/Passenger_Front/Passenger_Seat" })
            {
                Transform dest = vito.transform.Find(path);
                Transform src = nef.transform.Find(path);
                if (dest == null || src == null)
                {
                    Debug.LogWarning("[FC VITO SEATS] Sitzpfad nicht auf beiden Prefabs vorhanden: " + path);
                    continue;
                }
                Component d = dest.GetComponent(carSeat);
                Component o = src.GetComponent(carSeat);
                if (d == null || o == null) continue;
                foreach (Type t in new[] { seat, carSeat })
                {
                    foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic |
                                BindingFlags.Public | BindingFlags.DeclaredOnly))
                    {
                        // Nur serialisierte Konfigurationswerte, niemals Runtime-Zustaende,
                        // UnityEngine.Object-Referenzen oder Listener kopieren.
                        Type ft = f.FieldType;
                        if (ft != typeof(string) && ft != typeof(bool) && ft != typeof(int) && ft != typeof(float)) continue;
                        if (!Attribute.IsDefined(f, typeof(SerializeField)) && !f.IsPublic) continue;
                        f.SetValue(d, f.GetValue(o));
                    }
                }
                // Seat.Awake() benutzt sonst den Sitz-Transform an der TUER als
                // PassengerTarget, wenn die serialisierte Referenz im AssetBundle fehlt.
                // Der originale NEF besitzt eigene Driver_Target/Passenger_Target
                // Objekte im Cockpit. Ausschliesslich das Ziel im eigenen Vito setzen.
                string targetName = path.IndexOf("Driver_Seat", StringComparison.Ordinal) >= 0
                    ? "Driver_Target" : "Passenger_Target";
                Transform target = dest.parent == null ? null : dest.parent.Find(targetName);
                FieldInfo passengerTargetField = AccessTools.Field(seat, "passengerTarget");
                if (target != null && passengerTargetField != null)
                {
                    passengerTargetField.SetValue(d, target);
                    Debug.Log("[FC VITO SEATS] " + path + " -> " + targetName +
                        " (Innenraum-Position=" + target.localPosition + ")");
                }
                else
                    Debug.LogError("[FC VITO SEATS] PassengerTarget fehlt: " + path + "/" + targetName);
                repaired++;
                Debug.Log("[FC VITO SEATS] " + path + " | isDriver=" +
                    AccessTools.Field(carSeat, "isDriver")?.GetValue(d));
            }
            // Interaktions-Raycasts sind von den korrekten Unity-Layern der
            // Sitzobjekte und ihrer Collider abhaengig.
            Transform originalSeats = nef.transform.Find("Seats");
            Transform ownSeats = vito.transform.Find("Seats");
            if (originalSeats != null && ownSeats != null)
            {
                foreach (Transform dst in ownSeats.GetComponentsInChildren<Transform>(true))
                {
                    string path = FCVitoRelativePath(ownSeats, dst);
                    Transform src = path.Length == 0 ? originalSeats : originalSeats.Find(path);
                    if (src != null) dst.gameObject.layer = src.gameObject.layer;
                }
            }
            Debug.Log("[FC VITO SEATS] " + repaired + " NEF-Sitzkonfigurationen uebernommen; Sitz-Layer abgeglichen.");
        }

        // Tuer- und Lichtverbindungen werden vorerst nicht ueberschrieben.
        // Eine spaetere Reparatur darf nur nach Diagnose auf Vito-eigene
        // Referenzen zugreifen und keine NEF-Interaktionszustaende kopieren.

        // Exakt fehlende Unity-Referenzen reparieren, keine Interaktionskonfiguration,
        // keine Zustaende, keine Layer, keine komplette Licht- oder Tuerkomponente kopieren.
        // Referenzen koennen ausschliesslich auf Objekte im EIGENEN Vito zeigen.
        private static void FCVitoRepairOnlyMissingNativeReferences(GameObject vito, GameObject nef)
        {
            if (vito == null || nef == null || vito.name != "POL_VITO_FC") return;
            int doorBindings = 0, lightBindings = 0, unresolved = 0;
            var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            Type doorType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Door");
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            Type carLightType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLight");
            Type abstractLightType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.AbstractLight");
            if (doorType == null || gateType == null || carLightType == null || abstractLightType == null)
            {
                Debug.LogWarning("[FC VITO SAFE] Native Klassen nicht vollstaendig gefunden, keine riskante Umschreibung.");
                return;
            }

            // Door.gateAnimation darf nur eine Animation aus dem Vito referenzieren.
            FieldInfo animationField = doorType.GetField("gateAnimation", flags);
            FieldInfo contentField = gateType.GetField("content", flags);
            foreach (Component target in vito.GetComponentsInChildren(gateType, true))
            {
                string path = FCVitoRelativePath(vito.transform, target.transform);
                Transform originalNode = nef.transform.Find(path);
                Component source = originalNode == null ? null : originalNode.GetComponent(gateType);
                if (source == null) { unresolved++; continue; }
                if (animationField != null && animationField.GetValue(target) == null)
                {
                    var sourceAnim = animationField.GetValue(source) as Animation;
                    if (sourceAnim != null)
                    {
                        string animPath = FCVitoRelativePath(nef.transform, sourceAnim.transform);
                        Transform own = vito.transform.Find(animPath);
                        Animation ownAnim = own == null ? null : own.GetComponent<Animation>();
                        if (ownAnim != null) { animationField.SetValue(target, ownAnim); doorBindings++; }
                        else { unresolved++; Debug.LogWarning("[FC VITO DOORS] Lokale Animation fehlt: " + animPath); }
                    }
                }
                if (contentField != null && contentField.GetValue(target) == null)
                {
                    GameObject sourceContent = contentField.GetValue(source) as GameObject;
                    if (sourceContent != null)
                    {
                        string contentPath = FCVitoRelativePath(nef.transform, sourceContent.transform);
                        Transform own = vito.transform.Find(contentPath);
                        if (own != null) { contentField.SetValue(target, own.gameObject); doorBindings++; }
                        else { unresolved++; Debug.LogWarning("[FC VITO DOORS] Lokaler Content fehlt: " + contentPath); }
                    }
                }
            }

            // Nur leere Renderer-/Light-Arrays reparieren. Keine aktiven Licht-
            // zustaende, keine Emissionsfarben und kein gesamtes NEF-Licht kopieren.
            foreach (string fieldName in new[] { "lightMeshes", "lights" })
            {
                FieldInfo field = abstractLightType.GetField(fieldName, flags);
                if (field == null || !field.FieldType.IsArray) continue;
                Type elementType = field.FieldType.GetElementType();
                if (elementType == null) continue;
                foreach (Component target in vito.GetComponentsInChildren(carLightType, true))
                {
                    var destArray = field.GetValue(target) as Array;
                    if (destArray != null && destArray.Length > 0) continue;
                    string lightPath = FCVitoRelativePath(vito.transform, target.transform);
                    Transform originalNode = nef.transform.Find(lightPath);
                    Component original = originalNode == null ? null : originalNode.GetComponent(carLightType);
                    if (original == null) continue;
                    var originalArray = field.GetValue(original) as Array;
                    if (originalArray == null || originalArray.Length == 0) continue;
                    Array localArray = Array.CreateInstance(elementType, originalArray.Length);
                    bool allFound = true;
                    for (int i = 0; i < originalArray.Length; i++)
                    {
                        Component element = originalArray.GetValue(i) as Component;
                        if (element == null) { allFound = false; break; }
                        string objectPath = FCVitoRelativePath(nef.transform, element.transform);
                        Transform own = vito.transform.Find(objectPath);
                        Component local = own == null ? null : own.GetComponent(elementType);
                        if (local == null) { allFound = false; break; }
                        localArray.SetValue(local, i);
                    }
                    if (allFound) { field.SetValue(target, localArray); lightBindings++; }
                    else { unresolved++; Debug.LogWarning("[FC VITO LIGHTS] Fehlende Vito-Referenz unter " + lightPath + " (" + fieldName + ")"); }
                }
            }
            Debug.Log("[FC VITO SAFE] Nur fehlende lokale Referenzen: Tueren=" + doorBindings +
                " Lichtarrays=" + lightBindings + " NichtZuordenbar=" + unresolved +
                ". NEF unveraendert; keine Interaktions-/Lichtzustaende ueberschrieben.");
        }

        // Die beiden Gate-Komponenten liegen auf Seats/Driver und Seats/Passenger_Front.
        // Im exportierten Prefab besitzen sie keine eigenen Collider. Die
        // InteractiveObject-Basisklasse sammelt aber nur Collider am eigenen Objekt.
        // Ausserdem darf Gate.content den Sitz nicht bei geschlossener Tuer deaktivieren.
        private static void FCVitoRepairCabinDoorInteraction(GameObject vito, GameObject nef)
        {
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            Type doorType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Door");
            if (gateType == null || doorType == null) return;
            FieldInfo content = AccessTools.Field(gateType, "content");
            FieldInfo anim = AccessTools.Field(doorType, "gateAnimation");
            FieldInfo open = AccessTools.Field(doorType, "animOpen");
            FieldInfo close = AccessTools.Field(doorType, "animClose");
            foreach (string path in new[] { "Seats/Driver", "Seats/Passenger_Front" })
            {
                Transform dst = vito.transform.Find(path);
                Transform src = nef.transform.Find(path);
                if (dst == null || src == null) continue;
                Component gate = dst.GetComponent(gateType);
                Component donor = src.GetComponent(gateType);
                if (gate == null || donor == null) continue;
                // ORIGINALLOGIK WIEDERHERSTELLEN: Gate.content ist beim NEF
                // absichtlich Driver_Seat bzw. Passenger_Seat. Gate.Start()
                // sperrt den Sitz bei geschlossener Tuer; beim Oeffnen gibt
                // Gate.OnBegin() ihn wieder frei. Null war unser eigener Fehler.
                // Niemals die NEF-Instanz referenzieren: Ziel im Vito ermitteln.
                if (content != null)
                {
                    GameObject nativeContent = content.GetValue(donor) as GameObject;
                    if (nativeContent != null)
                    {
                        string pathInNef = FCVitoRelativePath(nef.transform, nativeContent.transform);
                        Transform ownContent = vito.transform.Find(pathInNef);
                        if (ownContent == null)
                            Debug.LogError("[FC VITO GATE CONTENT] Eigenes Ziel fehlt: " + pathInNef);
                        else
                        {
                            content.SetValue(gate, ownContent.gameObject);
                            Debug.Log("[FC VITO GATE CONTENT] " + path + " -> " + pathInNef + " (Vito-eigen)");
                        }
                    }
                }
                // Beim NEF bestimmt hideContent, ob der Sitz hinter der
                // geschlossenen Tuer gesperrt ist. Nur diesen Konfigurationswert
                // spiegeln, keine Laufzeitzustaende.
                FieldInfo hideContent = AccessTools.Field(gateType, "hideContent");
                if (hideContent != null)
                    hideContent.SetValue(gate, hideContent.GetValue(donor));
                // Ein exportiertes Prefab kann startInteractive verlieren.
                // Der Wert muss vor Awake korrekt sein, nicht erst nach Spawn.
                Type interactionBase = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Interaction");
                Type t = interactionBase;
                while (t != null)
                {
                    FieldInfo start = t.GetField("startInteractive", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (start != null) { start.SetValue(gate, start.GetValue(donor)); break; }
                    t = t.BaseType;
                }
                if (open != null && close != null)
                {
                    if (string.IsNullOrEmpty(open.GetValue(gate) as string))
                        open.SetValue(gate, open.GetValue(donor));
                    if (string.IsNullOrEmpty(close.GetValue(gate) as string))
                        close.SetValue(gate, close.GetValue(donor));
                }
                if (anim != null && anim.GetValue(gate) == null)
                {
                    Animation donorAnimation = anim.GetValue(donor) as Animation;
                    if (donorAnimation != null)
                    {
                        Transform ownAnim = vito.transform.Find(FCVitoRelativePath(nef.transform, donorAnimation.transform));
                        if (ownAnim != null) anim.SetValue(gate, ownAnim.GetComponent<Animation>());
                    }
                }
                // Trigger nur an der eigenen Gate-Komponente. Keine Kollision mit
                // der Fahrzeugphysik, keine Aenderung an Sitz-Collidern.
                if (dst.GetComponent<Collider>() == null)
                {
                    BoxCollider hitbox = dst.gameObject.AddComponent<BoxCollider>();
                    bool left = path.EndsWith("Driver", StringComparison.Ordinal);
                    hitbox.center = new Vector3(left ? -1.45f : 1.45f, 1.22f, 0.88f);
                    hitbox.size = new Vector3(0.24f, 1.45f, 0.95f);
                    hitbox.isTrigger = true;
                    Transform seat = dst.Find(left ? "Driver_Seat" : "Passenger_Seat");
                    if (seat != null) dst.gameObject.layer = seat.gameObject.layer;
                }
                Debug.Log("[FC VITO DOOR FIX] " + path + " | collider=" +
                    (dst.GetComponent<Collider>() != null) + " animation=" + (anim == null ? "field missing" :
                    (anim.GetValue(gate) != null).ToString()) + " | content=" +
                    (content == null ? "FELD_FEHLT" : ((content.GetValue(gate) as GameObject)?.name ?? "NULL")));
            }
        }

        // Der AssetBundle-Export setzt diese beiden separaten Leuchten auf
        // lightType=Default, daher fasst der CarLightController sie als dieselbe
        // Lichtfunktion zusammen. Die originalen Gruppen aus dem NEF uebernehmen.
        private static void FCVitoFixRearLightGroups(GameObject vito, GameObject nef)
        {
            Type carLight = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLight");
            FieldInfo group = carLight == null ? null : AccessTools.Field(carLight, "lightType");
            if (group == null) return;
            foreach (string name in new[] { "CarLight_Bremslichter", "CarLight_Rueckfahrscheinwerfer" })
            {
                string path = "LightSignals/" + name;
                Transform dst = vito.transform.Find(path);
                Transform src = nef.transform.Find(path);
                Component light = dst == null ? null : dst.GetComponent(carLight);
                Component donor = src == null ? null : src.GetComponent(carLight);
                if (light == null) continue;
                string original = donor == null ? null : group.GetValue(donor) as string;
                // Nur den tatsaechlichen Originalwert uebernehmen, niemals eine
                // frei erfundene Gruppe in den nativen Controller einfuehren.
                if (!string.IsNullOrEmpty(original)) group.SetValue(light, original);
                Debug.Log("[FC VITO REAR] " + path + " | native=" + (original ?? "unbekannt") +
                    " | current=" + group.GetValue(light) +
                    " | dauerhaft weisse Optik kann auch vom Material stammen");
            }
        }

        // Die aktuelle Vito-Diagnose zeigt zwei echte, reproduzierbare Exportverluste:
        // Door.animOpen/animClose = "open"/"close" obwohl die Animation-Komponente
        // die NEF_02_door_... Clips besitzt; und ALLE CarLight.lightType = "Default".
        // Kopiert ausschliesslich diese serialisierten Strings vom NEF (keine GameObjects,
        // Collider, Zustandsflags, Materialien, Licht- oder Animationsreferenzen).
        private static void FCVitoRestoreNativeDoorClipNamesAndLightTypes(GameObject vito, GameObject nef)
        {
            if (vito == null || nef == null || vito.name != "POL_VITO_FC") return;
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            Type doorType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Door");
            Type carLightType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLight");
            int fixedDoors = 0, fixedLights = 0, missing = 0;

            if (gateType != null && doorType != null)
            {
                FieldInfo openField = AccessTools.Field(doorType, "animOpen");
                FieldInfo closeField = AccessTools.Field(doorType, "animClose");
                FieldInfo gateAnimationField = AccessTools.Field(doorType, "gateAnimation");
                foreach (Component gate in vito.GetComponentsInChildren(gateType, true))
                {
                    string path = FCVitoRelativePath(vito.transform, gate.transform);
                    Transform donorTransform = nef.transform.Find(path);
                    Component donor = donorTransform == null ? null : donorTransform.GetComponent(gateType);
                    if (donor == null || openField == null || closeField == null) { missing++; continue; }
                    string openName = openField.GetValue(donor) as string;
                    string closeName = closeField.GetValue(donor) as string;
                    Animation animation = gateAnimationField == null ? null : gateAnimationField.GetValue(gate) as Animation;
                    if (animation == null || string.IsNullOrEmpty(openName) || string.IsNullOrEmpty(closeName) ||
                        animation[openName] == null || animation[closeName] == null)
                    {
                        missing++;
                        Debug.LogWarning("[FC VITO RESTORE DOOR] Clip/Animation fehlt " + path +
                            " open=" + openName + " close=" + closeName + "; unveraendert");
                        continue;
                    }
                    // Keine bestehende Interaktion, Gate.content oder Animation veraendern.
                    openField.SetValue(gate, openName);
                    closeField.SetValue(gate, closeName);
                    fixedDoors++;
                    Debug.Log("[FC VITO RESTORE DOOR] " + path + " -> " + openName + " / " + closeName);
                }
            }

            if (carLightType != null)
            {
                FieldInfo typeField = AccessTools.Field(carLightType, "lightType");
                if (typeField != null)
                {
                    foreach (Component light in vito.GetComponentsInChildren(carLightType, true))
                    {
                        string path = FCVitoRelativePath(vito.transform, light.transform);
                        Transform donorTransform = nef.transform.Find(path);
                        Component donor = donorTransform == null ? null : donorTransform.GetComponent(carLightType);
                        if (donor == null) { missing++; continue; }
                        string original = typeField.GetValue(donor) as string;
                        if (string.IsNullOrEmpty(original)) { missing++; continue; }
                        string current = typeField.GetValue(light) as string;
                        if (current != original)
                        {
                            typeField.SetValue(light, original);
                            fixedLights++;
                            Debug.Log("[FC VITO RESTORE LIGHT] " + path + " " + current + " -> " + original);
                        }
                    }
                }
            }
            Debug.Log("[FC VITO RESTORE] Tuerclips=" + fixedDoors + " Lichtgruppen=" + fixedLights +
                " FehlendeZuordnungen=" + missing + "; nur String-Felder geaendert");
        }

        // Lichtkurven der Originalkomponenten uebernehmen, aber keine
        // Renderer, fremden Lichtobjekte oder aktive Laufzeitzustaende.
        // CarLightCurve.Update() wertet die eigene emissionCurve aus; wenn der
        // AssetBundle-Export diese veraendert hat, stimmt der Blinkrhythmus nicht.
        private static void FCVitoRestoreNativeLightCurves(GameObject vito, GameObject nef)
        {
            Type curveType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightCurve");
            Type abstractType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.AbstractLight");
            if (curveType == null || abstractType == null) return;
            FieldInfo emission = AccessTools.Field(curveType, "emissionCurve");
            FieldInfo phase = AccessTools.Field(curveType, "phaseOffset");
            FieldInfo emissiveColor = AccessTools.Field(abstractType, "emissiveColor");
            FieldInfo emissiveStrength = AccessTools.Field(abstractType, "emissiveStrength");
            int count = 0;
            foreach (Component own in vito.GetComponentsInChildren(curveType, true))
            {
                string path = FCVitoRelativePath(vito.transform, own.transform);
                Transform n = nef.transform.Find(path);
                Component original = n == null ? null : n.GetComponent(curveType);
                if (original == null) continue;
                if (emission != null)
                {
                    AnimationCurve originalCurve = emission.GetValue(original) as AnimationCurve;
                    if (originalCurve != null)
                    {
                        var clone = new AnimationCurve(originalCurve.keys);
                        clone.preWrapMode = originalCurve.preWrapMode;
                        clone.postWrapMode = originalCurve.postWrapMode;
                        emission.SetValue(own, clone);
                    }
                }
                if (phase != null) phase.SetValue(own, phase.GetValue(original));
                if (emissiveColor != null) emissiveColor.SetValue(own, emissiveColor.GetValue(original));
                if (emissiveStrength != null) emissiveStrength.SetValue(own, emissiveStrength.GetValue(original));
                count++;
            }
            Debug.Log("[FC VITO LIGHTCURVES] " + count + " lokale Blinker-/Blaulichtkurven uebernommen.");
        }

        // Ein zweiter Exportverlust betrifft den Fokusabstand: In der nativen
        // InteractionQuery.IsInRange wird NICHT die Position des getroffenen
        // Tuercolliders verwendet, sondern Gate.GetInteractPositionWS().
        // Bei Seats/Driver liegt die Gate-Transform am Fahrzeugursprung. Ohne
        // alignTarget=Seats/Driver/Align ist die Tuer ausserhalb der nativen
        // Reichweite (1.7 m), obwohl man direkt neben dem Tuergriff steht.
        private static void FCVitoBindNativeGateAlignment(GameObject vito, GameObject nef)
        {
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            Type interactionType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Interaction");
            if (gateType == null || interactionType == null)
                throw new InvalidOperationException("Vito: Gate/Interaction fuer Alignment nicht gefunden.");
            FieldInfo alignTarget = null, alignDistance = null, alignAngle = null, startInteractive = null;
            for (Type baseType = interactionType; baseType != null; baseType = baseType.BaseType)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                if (alignTarget == null) alignTarget = baseType.GetField("alignTarget", flags);
                if (alignDistance == null) alignDistance = baseType.GetField("alignDistance", flags);
                if (alignAngle == null) alignAngle = baseType.GetField("alignAngle", flags);
                if (startInteractive == null) startInteractive = baseType.GetField("startInteractive", flags);
            }
            if (alignTarget == null)
                throw new InvalidOperationException("Vito: InteractiveObject.alignTarget fehlt.");
            foreach (string path in new[] { "Seats/Driver", "Seats/Passenger_Front",
                "Visuals/Backdoor", "Visuals/SlideDoor_L", "Visuals/SlideDoor_R" })
            {
                Transform ownNode = vito.transform.Find(path);
                Transform donorNode = nef.transform.Find(path);
                Component gate = ownNode == null ? null : ownNode.GetComponent(gateType);
                Component donor = donorNode == null ? null : donorNode.GetComponent(gateType);
                if (gate == null || donor == null)
                    throw new InvalidOperationException("Vito: Gate/NEF-Gate fehlt: " + path);
                Transform sourceAlign = alignTarget.GetValue(donor) as Transform;
                if (sourceAlign != null)
                {
                    string localPath = FCVitoRelativePath(nef.transform, sourceAlign);
                    Transform ownAlign = vito.transform.Find(localPath);
                    if (ownAlign == null)
                        throw new InvalidOperationException("Vito: alignTarget Gegenstueck fehlt: " + localPath);
                    alignTarget.SetValue(gate, ownAlign);
                }
                else if (path == "Seats/Driver" || path == "Seats/Passenger_Front")
                {
                    Transform ownAlign = ownNode.Find("Align");
                    if (ownAlign != null) alignTarget.SetValue(gate, ownAlign);
                }
                if (alignDistance != null) alignDistance.SetValue(gate, alignDistance.GetValue(donor));
                if (alignAngle != null) alignAngle.SetValue(gate, alignAngle.GetValue(donor));
                if (startInteractive != null) startInteractive.SetValue(gate, startInteractive.GetValue(donor));
                Transform target = alignTarget.GetValue(gate) as Transform;
                Debug.Log("[FC VITO ALIGN] " + path + " -> " +
                    (target == null ? "Gate-Transform" : FCVitoRelativePath(vito.transform, target)) +
                    " distance=" + (alignDistance == null ? "?" : alignDistance.GetValue(gate)));
            }
        }

        // INTERAKTIONSURSACHE anhand des echten Spielquellcodes verifiziert:
        // InteractionQuery.EvaluateHits nimmt bei einem InteractiveProxy NUR dessen
        // Interaction bzw. Seat. Wenn beide NULL sind, wird der Treffer geblockt;
        // ein Gate an einem anderen Transform wird NICHT gesucht.
        // In diesem Prefab sind alle fuenf Proxies leer. Sie werden mit den
        // Vito-eigenen vorhandenen Gate-Komponenten verknuepft, keine neuen
        // Tuer-/Netcode-Objekte erzeugt. Damit erscheint das originale 'Open'.
        private static void FCVitoBindDoorProxies(GameObject vito)
        {
            Type proxyType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.InteractiveProxy");
            Type interactionType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Interaction");
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            if (proxyType == null || interactionType == null || gateType == null)
                throw new InvalidOperationException("Vito: Native InteractiveProxy/Interaction/Gate-Klasse nicht gefunden.");
            FieldInfo interactionField = AccessTools.Field(proxyType, "interaction");
            if (interactionField == null)
                throw new InvalidOperationException("Vito: InteractiveProxy.interaction fehlt.");
            int connected = 0;
            foreach (string[] pair in new string[][]
            {
                new string[] { "Visuals/Door_L", "Seats/Driver" },
                new string[] { "Visuals/Door_R", "Seats/Passenger_Front" },
                new string[] { "Visuals/Backdoor", "Visuals/Backdoor" },
                new string[] { "Visuals/SlideDoor_L", "Visuals/SlideDoor_L" },
                new string[] { "Visuals/SlideDoor_R", "Visuals/SlideDoor_R" }
            })
            {
                Transform visual = vito.transform.Find(pair[0]);
                Transform gateNode = vito.transform.Find(pair[1]);
                Component proxy = visual == null ? null : visual.GetComponent(proxyType);
                Component gate = gateNode == null ? null : gateNode.GetComponent(gateType);
                if (proxy == null || gate == null || !interactionType.IsInstanceOfType(gate))
                    throw new InvalidOperationException("Vito: Proxy/Gate fehlt: " + pair[0] + " -> " + pair[1]);
                // Nur das eigene Vito-GameObject referenzieren; nicht das NEF.
                if ((interactionField.GetValue(proxy) as Component) != gate)
                    interactionField.SetValue(proxy, gate);
                if ((interactionField.GetValue(proxy) as Component) != gate)
                    throw new InvalidOperationException("Vito: Proxy-Bindung fehlgeschlagen: " + pair[0]);
                // Ein visuelles Tuer-Objekt muss fuer die Raycast-Fokusabfrage
                // einen aktiven eigenen Trigger besitzen (ist im Prefab vorhanden).
                Collider hitbox = visual.GetComponent<Collider>();
                if (hitbox == null)
                    throw new InvalidOperationException("Vito: visueller Tuercollider fehlt: " + pair[0]);
                if (!hitbox.enabled) hitbox.enabled = true;
                connected++;
                Debug.Log("[FC VITO PROXY] " + pair[0] + " => " + pair[1] +
                    " | local=True collider=" + hitbox.enabled +
                    " layer=" + visual.gameObject.layer);
            }
            Debug.Log("[FC VITO PROXY] " + connected + "/5 originale Tuer-Proxies verbunden.");
        }

        // Car.Update verwendet native einzelne CarLight-Felder fuer Brems- und
        // Rueckfahrlicht. Beim AssetBundle-Export fehlen oft genau diese
        // Component-Referenzen; dann bleibt die Lichtsteuerung unverbunden.
        // Die Zuweisung bildet NEF-Transformpfade auf EIGENE Vito-Objekte ab.
        private static void FCVitoBindNativeCarReferences(GameObject vito, GameObject nef)
        {
            Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
            if (carType == null) throw new InvalidOperationException("Vito: Car-Klasse nicht gefunden.");
            Component ownCar = vito.GetComponent(carType);
            Component donorCar = nef.GetComponent(carType);
            if (ownCar == null || donorCar == null)
                throw new InvalidOperationException("Vito: Car-Komponente fehlt.");
            foreach (string name in new[] { "brakeLight", "reverseLight", "reverseSignal", "centerOfMass" })
            {
                FieldInfo field = AccessTools.Field(carType, name);
                if (field == null)
                {
                    Debug.LogWarning("[FC VITO CAR REF] Feld fehlt: " + name);
                    continue;
                }
                Component component = field.GetValue(donorCar) as Component;
                if (component == null)
                {
                    Debug.LogWarning("[FC VITO CAR REF] Original-NEF Referenz leer: " + name);
                    continue;
                }
                string path = FCVitoRelativePath(nef.transform, component.transform);
                Transform localNode = vito.transform.Find(path);
                Component own = localNode == null ? null :
                    (field.FieldType == typeof(Transform) ? (Component)localNode : localNode.GetComponent(field.FieldType));
                if (own == null)
                {
                    if (name == "reverseSignal" || name == "centerOfMass")
                    {
                        Debug.LogWarning("[FC VITO CAR REF] Optionale lokale Referenz fehlt: " + name + " -> " + path);
                        continue;
                    }
                    throw new InvalidOperationException("Vito: Car." + name +
                        " hat kein lokales Gegenstueck: " + path);
                }
                field.SetValue(ownCar, own);
                Debug.Log("[FC VITO CAR REF] " + name + " => " + path);
            }
        }

        private static void FCVitoTryOptionalPatch(string name, Action patch)
        {
            try { patch(); }
            catch (Exception ex)
            {
                Debug.LogWarning("[FC VITO OPTIONAL] " + name + " fehlgeschlagen, " +
                    "funktionierende Fahrzeugbasis bleibt erhalten: " + ex.GetBaseException().Message);
            }
        }

        // Die native Spieleranimation stammt aus Interaction.interactAnimMode,
        // nicht aus dem Tuer-AnimationClip. Exportierte Prefabs koennen diesen
        // Wert und die IK-Transform-Arrays verlieren. Nur Konfigurationsfelder
        // abgleichen: keine Runtime-Flags, keine laufenden Interaktionen.
        private static void FCVitoRestoreAvatarInteractions(GameObject vito, GameObject nef)
        {
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            Type interactionType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Interaction");
            Type ikType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.InteractionIKTarget");
            if (gateType == null || interactionType == null)
            {
                Debug.LogWarning("[FC VITO AVATAR] Gate/Interaction-Typ nicht gefunden.");
                return;
            }
            int gates = 0, ikFixed = 0;
            foreach (string path in new[] { "Seats/Driver", "Seats/Passenger_Front",
                "Visuals/Backdoor", "Visuals/SlideDoor_L", "Visuals/SlideDoor_R" })
            {
                Transform own = vito.transform.Find(path);
                Transform source = nef.transform.Find(path);
                Component gate = own == null ? null : own.GetComponent(gateType);
                Component donor = source == null ? null : source.GetComponent(gateType);
                if (gate == null || donor == null)
                {
                    Debug.LogWarning("[FC VITO AVATAR] Gate fehlt: " + path);
                    continue;
                }
                foreach (string name in new[] { "interactAnimMode", "holdInteractAnim",
                    "itemAnimation", "forceFirstPersonCamera", "disableCC" })
                {
                    FieldInfo f = AccessTools.Field(interactionType, name);
                    if (f != null) f.SetValue(gate, f.GetValue(donor));
                }
                FieldInfo cam = AccessTools.Field(interactionType, "customCameraTarget");
                if (cam != null)
                {
                    Transform sourceTarget = cam.GetValue(donor) as Transform;
                    if (sourceTarget != null && (sourceTarget == nef.transform ||
                        sourceTarget.IsChildOf(nef.transform)))
                    {
                        Transform ownTarget = vito.transform.Find(FCVitoRelativePath(nef.transform, sourceTarget));
                        if (ownTarget != null) cam.SetValue(gate, ownTarget);
                    }
                }
                // Gate.IsUseable sperrt sonst das Schliessen der Fahrertuer,
                // solange der im Gate.content befindliche Sitz benutzt wird.
                foreach (string fieldName in new[] { "checkInteractivesOnClose", "ignoreChildGates" })
                {
                    FieldInfo f = AccessTools.Field(gateType, fieldName);
                    if (f != null) f.SetValue(gate, f.GetValue(donor));
                }
                FieldInfo modeField = AccessTools.Field(interactionType, "interactAnimMode");
                Debug.Log("[FC VITO AVATAR] " + path + " | Spieler-AnimMode=" +
                    (modeField == null ? "?" : modeField.GetValue(gate).ToString()) +
                    " (NEF=" + (modeField == null ? "?" : modeField.GetValue(donor).ToString()) + ")");
                gates++;
            }
            // IK-Targets nicht auf das originale NEF zeigen lassen. Die eigenen
            // Gegenstuecke sind nach relativen Hierarchiepfaden eindeutig.
            if (ikType != null)
            {
                foreach (Component target in vito.GetComponentsInChildren(ikType, true))
                {
                    string path = FCVitoRelativePath(vito.transform, target.transform);
                    Transform nativeNode = nef.transform.Find(path);
                    Component donor = nativeNode == null ? null : nativeNode.GetComponent(ikType);
                    if (donor == null) continue;
                    foreach (string name in new[] { "ikGoal", "multiIKGoal" })
                    {
                        FieldInfo field = AccessTools.Field(ikType, name);
                        if (field == null) continue;
                        object value = field.GetValue(donor);
                        if (value is Array a) value = a.Clone();
                        field.SetValue(target, value);
                    }
                    FieldInfo targets = AccessTools.Field(ikType, "ikTargets");
                    Transform[] originals = targets?.GetValue(donor) as Transform[];
                    if (targets == null || originals == null) continue;
                    var local = new Transform[originals.Length];
                    bool valid = true;
                    for (int i = 0; i < originals.Length; i++)
                    {
                        if (originals[i] == null) { valid = false; break; }
                        Transform ownTarget = vito.transform.Find(FCVitoRelativePath(nef.transform, originals[i]));
                        if (ownTarget == null) { valid = false; break; }
                        local[i] = ownTarget;
                    }
                    if (valid) { targets.SetValue(target, local); ikFixed++; }
                    else Debug.LogWarning("[FC VITO AVATAR] IK-Ziel im Vito nicht gefunden: " + path);
                }
            }
            // Sitzanimationen wurden bereits in FCVitoRepairSeats aus dem NEF
            // kopiert, bevor Seat.Awake deren String-Hashes erzeugt.
            Type seatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
            if (seatType != null)
            {
                foreach (string path in new[] { "Seats/Driver/Driver_Seat",
                    "Seats/Passenger_Front/Passenger_Seat" })
                {
                    Component seat = vito.transform.Find(path)?.GetComponent(seatType);
                    FieldInfo enter = AccessTools.Field(seatType, "enterAnimation");
                    FieldInfo leave = AccessTools.Field(seatType, "leaveAnimation");
                    FieldInfo mode = AccessTools.Field(seatType, "seatMode");
                    if (seat != null) Debug.Log("[FC VITO AVATAR SEAT] " + path +
                        " enter=" + (enter?.GetValue(seat) ?? "<leer>") +
                        " leave=" + (leave?.GetValue(seat) ?? "<leer>") +
                        " mode=" + (mode?.GetValue(seat) ?? "?"));
                }
            }
            Debug.Log("[FC VITO AVATAR] NEF-Interaktionsmodi=" + gates + " IK-Referenzen=" + ikFixed);
        }

        // Auf den beiden CarSeats sitzt eine InteractionColliderToggle-Komponente.
        // Diese wechselt beim Benutzen der Tuer zwischen den Collidern 'auf'
        // und 'zu'. Im Export koennen die Collider-Arrays leer sein: Dann
        // ist die Tuer nach dem Einsteigen von innen nicht mehr anwählbar.
        private static void FCVitoRestoreSeatColliderToggles(GameObject vito, GameObject nef)
        {
            Type toggleType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.InteractionColliderToggle");
            if (toggleType == null) return;
            int repaired = 0;
            foreach (Component own in vito.GetComponentsInChildren(toggleType, true))
            {
                string path = FCVitoRelativePath(vito.transform, own.transform);
                Transform sourceNode = nef.transform.Find(path);
                Component donor = sourceNode == null ? null : sourceNode.GetComponent(toggleType);
                if (donor == null) continue;
                foreach (string arrayName in new[] { "openCollider", "closeCollider" })
                {
                    FieldInfo field = AccessTools.Field(toggleType, arrayName);
                    Collider[] source = field?.GetValue(donor) as Collider[];
                    if (field == null || source == null) continue;
                    Collider[] local = new Collider[source.Length];
                    bool ok = true;
                    for (int i = 0; i < source.Length; i++)
                    {
                        Collider sourceCollider = source[i];
                        if (sourceCollider == null || (!sourceCollider.transform.IsChildOf(nef.transform) &&
                            sourceCollider.transform != nef.transform)) { ok = false; break; }
                        Transform localNode = vito.transform.Find(FCVitoRelativePath(nef.transform, sourceCollider.transform));
                        if (localNode == null) { ok = false; break; }
                        // Pro Objekt koennen zwei BoxCollider existieren: anhand
                        // ihrer Position in der Collider-Komponentenliste abbilden.
                        Collider[] sourceComponents = sourceCollider.GetComponents<Collider>();
                        Collider[] ownComponents = localNode.GetComponents<Collider>();
                        int index = Array.IndexOf(sourceComponents, sourceCollider);
                        if (index < 0 || index >= ownComponents.Length ||
                            ownComponents[index].GetType() != sourceCollider.GetType())
                        { ok = false; break; }
                        local[i] = ownComponents[index];
                    }
                    if (ok)
                    {
                        field.SetValue(own, local);
                        repaired++;
                        Debug.Log("[FC VITO COLLIDER TOGGLE] " + path + " " + arrayName +
                            "=" + local.Length + " (NEF-referenzgleich, aber Vito-eigen)");
                    }
                    else Debug.LogWarning("[FC VITO COLLIDER TOGGLE] " + path +
                        " " + arrayName + " nicht eindeutig abbildbar – vorhandene Werte bleiben.");
                }
            }
            Debug.Log("[FC VITO COLLIDER TOGGLE] Zuordnungen=" + repaired);
        }

        // AIDriver.Start() erzeugt sein AICarInfo aus obbCenter/obbSize und
        // registriert es im AIRoadNetwork.emCarList. Andere Verkehrsteilnehmer
        // verwenden diese Werte fuer die Kollisionsvermeidung, auch wenn sie
        // selbst keine vollstaendige Unity-Physik verwenden.
        private static void FCVitoPrepareNativeTrafficCollision(GameObject vito, GameObject nef)
        {
            // Originale Kollisions-Layer auf eigene Vito-Objekte uebertragen.
            // Keine fremden Collider oder Fahrzeugmeshes hinzufuegen.
            vito.layer = nef.layer;
            BoxCollider ownBody = vito.GetComponent<BoxCollider>();
            BoxCollider nativeBody = nef.GetComponent<BoxCollider>();
            if (ownBody != null && nativeBody != null)
            {
                ownBody.isTrigger = nativeBody.isTrigger;
                ownBody.enabled = nativeBody.enabled;
                // Fahrzeugform beibehalten: die eigene Vito-Hitbox nicht durch
                // eine potentiell andere NEF-Abmessung ersetzen.
                Debug.Log("[FC VITO COLLISION] BodyCollider enabled=" + ownBody.enabled +
                    " trigger=" + ownBody.isTrigger + " size=" + ownBody.size +
                    " layer=" + vito.layer + " (NEF=" + nef.layer + ")");
            }
            Rigidbody rigidbody = vito.GetComponent<Rigidbody>();
            if (rigidbody != null) rigidbody.detectCollisions = true;
            Type aiType = AccessTools.TypeByName("AIDriver");
            Component ownAI = aiType == null ? null : vito.GetComponent(aiType);
            Component donorAI = aiType == null ? null : nef.GetComponent(aiType);
            if (ownAI != null && donorAI != null)
            {
                foreach (string name in new[] { "obbCenter", "obbSize",
                    "topSpeed", "brakedistanceOverride", "forwardNodeOffset",
                    "reverseNodeOffset", "useSpeedScaleOnNodeDirectionSwitch",
                    "steerChangeScale" })
                {
                    FieldInfo field = AccessTools.Field(aiType, name);
                    if (field != null) field.SetValue(ownAI, field.GetValue(donorAI));
                }
                FieldInfo size = AccessTools.Field(aiType, "obbSize");
                FieldInfo center = AccessTools.Field(aiType, "obbCenter");
                Debug.Log("[FC VITO AI] AIDriver-OBB=" + (size?.GetValue(ownAI) ?? "?") +
                    " center=" + (center?.GetValue(ownAI) ?? "?") +
                    " (originale NEF-Verkehrserkennung)");
            }
            else Debug.LogWarning("[FC VITO AI] Originaler AIDriver fehlt auf Vito oder NEF.");
        }

        // Im Unity-Export sind alle Skidmarker/TrailRenderer auf emitting=true.
        // Das originale WheelConnection.Awake schaltet sie nur aus, wenn das
        // private Feld skidmarkRenderer korrekt verbunden ist.
        private static void FCVitoPrepareSkidmarkers(GameObject vito)
        {
            Type wheelType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.WheelConnection");
            FieldInfo skid = wheelType == null ? null : AccessTools.Field(wheelType, "skidmarkRenderer");
            int fixedCount = 0;
            foreach (string wheel in new[] { "Wheel_VL", "Wheel_VR", "Wheel_HL", "Wheel_HR" })
            {
                Transform group = vito.transform.Find("Visuals/" + wheel);
                if (group == null) continue;
                TrailRenderer trail = group.Find("Skidmarker")?.GetComponent<TrailRenderer>();
                if (trail == null) continue;
                trail.emitting = false;
                trail.Clear();
                Component conn = wheelType == null ? null : group.GetComponent(wheelType);
                if (conn != null && skid != null) skid.SetValue(conn, trail);
                fixedCount++;
            }
            Debug.Log("[FC VITO SKID] TrailRenderer initial deaktiviert=" + fixedCount);
        }

        // Hintere normale CarLight-Komponenten besitzen ebenfalls die Felder
        // emissiveColor/emissiveStrength. Die bisherige Reparatur erfasste nur
        // CarLightCurve (Blaulicht), nicht Brems- und Rueckfahrscheinwerfer.
        private static void FCVitoRestoreNativeLightProperties(GameObject vito, GameObject nef)
        {
            Type carLight = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLight");
            Type abstractLight = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.AbstractLight");
            if (carLight == null || abstractLight == null) return;
            FieldInfo color = AccessTools.Field(abstractLight, "emissiveColor");
            FieldInfo strength = AccessTools.Field(abstractLight, "emissiveStrength");
            int copied = 0;
            foreach (Component own in vito.GetComponentsInChildren(carLight, true))
            {
                string path = FCVitoRelativePath(vito.transform, own.transform);
                Component donor = nef.transform.Find(path)?.GetComponent(carLight);
                if (donor == null) continue;
                if (color != null) color.SetValue(own, color.GetValue(donor));
                if (strength != null) strength.SetValue(own, strength.GetValue(donor));
                copied++;
                if (path == "LightSignals/CarLight_Bremslichter" ||
                    path == "LightSignals/CarLight_Rueckfahrscheinwerfer")
                {
                    // Car.Update regelt genau diese beiden Komponenten selbst.
                    // Beim Prefab-Export sind beide 'enabled=true'; der originale
                    // Startwert darf nicht dauerhaft eingeschaltet bleiben.
                    Behaviour ownBehaviour = own as Behaviour;
                    // Das Original-Car.Update setzt diese beiden Flags bei
                    // Bremse/Rueckwaertsgang aktiv selbst. Start immer AUS.
                    if (ownBehaviour != null) ownBehaviour.enabled = false;
                    Debug.Log("[FC VITO REAR COLOR] " + path + " emission=" +
                        (color?.GetValue(own) ?? "?") + " strength=" +
                        (strength?.GetValue(own) ?? "?") + " enabled=" +
                        (ownBehaviour?.enabled.ToString() ?? "?") + " (NEF)");
                }
            }
            // Lichtmeshes mit Namen *_red haben bei der neuen Textur teilweise
            // eine weisse Grundfarbe. Nur diese drei Vito-Renderer separat
            // (Material-Kopien) rot faerben, nie das Original-NEF-Material.
            FCVitoTintRearRedMeshes(vito);
            Debug.Log("[FC VITO LIGHTCOLOR] " + copied + " NEF-Lichtemissionen uebernommen.");
        }

        private static void FCVitoTintRearRedMeshes(GameObject vito)
        {
            int modified = 0;
            foreach (string path in new[] { "Visuals/Lights/L_backlight_red",
                "Visuals/Lights/L_stoplight_red", "Visuals/Backdoor/L_Stop_red_backdoor" })
            {
                Renderer renderer = vito.transform.Find(path)?.GetComponent<Renderer>();
                if (renderer == null) continue;
                Material[] original = renderer.sharedMaterials;
                Material[] tint = new Material[original.Length];
                bool changed = false;
                for (int i = 0; i < original.Length; i++)
                {
                    Material source = original[i];
                    if (source == null) continue;
                    string colorProperty = source.HasProperty("_Color") ? "_Color" :
                        (source.HasProperty("_BaseColor") ? "_BaseColor" : "");
                    if (colorProperty.Length == 0) { tint[i] = source; continue; }
                    Color baseColor = source.GetColor(colorProperty);
                    // Bereits rote Materialien nicht doppelt veraendern.
                    if (baseColor.g < 0.25f && baseColor.b < 0.25f)
                    { tint[i] = source; continue; }
                    Material copy = new Material(source);
                    copy.name = source.name + "_FC_VITO_REAR_RED";
                    copy.SetColor(colorProperty, new Color(
                        Mathf.Max(baseColor.r, 0.8f),
                        Mathf.Min(baseColor.g, 0.12f),
                        Mathf.Min(baseColor.b, 0.12f), baseColor.a));
                    tint[i] = copy;
                    changed = true;
                }
                if (changed)
                {
                    renderer.sharedMaterials = tint;
                    modified++;
                }
                Debug.Log("[FC VITO REAR RED] " + path + " | Material-Farbkorrektur=" + changed);
            }
            Debug.Log("[FC VITO REAR RED] Korrigierte lokale Renderer=" + modified);
        }

        // =========================================================================
        // VITO-NACHARBEITEN: originaler Cockpit-Panel-Lifecycle, Kamera,
        // Sondersignal-KI und Sitz-Geometriediagnose. Nur dieses Vito-Prefab.
        // =========================================================================
        private static void FCVitoRestorePanelBindings(GameObject vito, GameObject nef)
        {
            Type panelType = AccessTools.TypeByName("LocalPanel.CarPanel");
            Type controllerType = AccessTools.TypeByName("LocalPanel.CarPanelController");
            Type elementType = AccessTools.TypeByName("LocalPanel.PanelElement");
            Type indicatorType = AccessTools.TypeByName("LocalPanel.LightSoundIndicator");
            Type lightButtonType = AccessTools.TypeByName("LocalPanel.LightSoundButton");
            Type seatFilterType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.SeatFilter");
            if (panelType == null || controllerType == null || elementType == null || indicatorType == null)
                throw new InvalidOperationException("Native LocalPanel-Typen fehlen.");
            int panels = 0, elements = 0, seatFilters = 0, groups = 0;
            Component[] ownPanels = vito.GetComponentsInChildren(panelType, true);
            foreach (Component ownPanel in ownPanels)
            {
                string panelPath = FCVitoRelativePath(vito.transform, ownPanel.transform);
                Transform donorNode = nef.transform.Find(panelPath);
                Component donorPanel = donorNode == null ? null : donorNode.GetComponent(panelType);
                if (donorPanel == null) continue;
                // Keine Laufzeit-Controller des Originalfahrzeugs übernehmen.
                // CarPanelController.Awake ruft Setup() auf und bindet die eigenen Panels.
                if (ownPanel.gameObject.activeSelf != donorPanel.gameObject.activeSelf)
                    ownPanel.gameObject.SetActive(donorPanel.gameObject.activeSelf);
                panels++;
                foreach (Component ownElement in ownPanel.GetComponentsInChildren(elementType, true))
                {
                    string path = FCVitoRelativePath(vito.transform, ownElement.transform);
                    Transform nativeElement = nef.transform.Find(path);
                    if (nativeElement == null) continue;
                    Component[] donorComponents = nativeElement.GetComponents(ownElement.GetType());
                    Component[] ownComponents = ownElement.GetComponents(ownElement.GetType());
                    int elementIndex = Array.IndexOf(ownComponents, ownElement);
                    if (elementIndex < 0 || elementIndex >= donorComponents.Length) continue;
                    Component source = donorComponents[elementIndex];
                    // Auch die vom Export verlorenen Funktions-Enums und booleschen
                    // Button-Konfigurationen gehören zur nativen Bedienlogik.
                    for (Type walk = ownElement.GetType(); walk != null && walk != typeof(MonoBehaviour); walk = walk.BaseType)
                        foreach (FieldInfo config in walk.GetFields(BindingFlags.Instance |
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (config.IsStatic || config.IsInitOnly) continue;
                            Type fieldType = config.FieldType;
                            if (fieldType != typeof(string) && fieldType != typeof(bool) &&
                                fieldType != typeof(int) && fieldType != typeof(float) && !fieldType.IsEnum)
                                continue;
                            if (!config.IsPublic && !Attribute.IsDefined(config, typeof(SerializeField))) continue;
                            config.SetValue(ownElement, config.GetValue(source));
                        }
                    // PanelElement: native Sprite-Konfiguration / Collider und PanelSound.
                    // Bei Unity-Assets (Sprite) sind gemeinsame Referenzen unproblematisch;
                    // bei Szenenobjekten ausschließlich lokale Vito-Pendants.
                    foreach (string name in new[] { "offState", "onState", "activeState", "target", "targetImage", "btn", "panelSound" })
                    {
                        FieldInfo f = FCVitoFindPrivateField(elementType, name);
                        if (f == null) continue;
                        object raw = f.GetValue(source);
                        if (raw is Component c) raw = FCVitoResolveOwnComponent(vito, nef, c);
                        if (raw is GameObject go)
                        {
                            Transform local = vito.transform.Find(FCVitoRelativePath(nef.transform, go.transform));
                            raw = local == null ? null : local.gameObject;
                        }
                        if (raw != null) f.SetValue(ownElement, raw);
                    }
                    // Die LightSoundGroup-Tabelle wird beim Export oft als leeres
                    // Serializable-Objekt angelegt, wodurch sämtliche Buttons no-op sind.
                    // Nur die serialisierte Konfiguration klonen, nicht runtime Masks.
                    if (lightButtonType != null && lightButtonType.IsInstanceOfType(ownElement))
                    {
                        foreach (string name in new[] { "lightgroup", "soundgroup" })
                        {
                            FieldInfo f = FCVitoFindPrivateField(indicatorType, name);
                            if (f == null) continue;
                            object originalGroup = f.GetValue(source);
                            object clone = FCVitoCloneLightSoundGroup(originalGroup);
                            if (clone != null) { f.SetValue(ownElement, clone); groups++; }
                        }
                        foreach (string name in new[] { "lightPrerequisitsNames", "soundPrerequisitsNames" })
                        {
                            FieldInfo f = FCVitoFindPrivateField(ownElement.GetType(), name);
                            if (f == null) continue;
                            string[] nativeNames = f.GetValue(source) as string[];
                            if (nativeNames != null) f.SetValue(ownElement, (string[])nativeNames.Clone());
                        }
                    }
                    // Collider und LocalInteraction muessen auf der exakt gleichen
                    // Interaktionsebene wie im originalen NEF liegen.
                    ownElement.gameObject.layer = source.gameObject.layer;
                    // PanelElement.Setup wird beim nativen Controller.Awake ausgefuehrt.
                    // Schon vor dem Instantiate keine NEF-eigenen Panelreferenzen behalten.
                    FieldInfo parent = FCVitoFindPrivateField(elementType, "parentPanel");
                    if (parent != null) parent.SetValue(ownElement, ownPanel);
                    // Buttons müssen im laufenden Fahrzeug aktive LocalInteraction-
                    // Komponenten besitzen. Kein nachträgliches Instantiate/AddComponent.
                    Type localInteractionType = AccessTools.TypeByName("LocalInteraction");
                    Component localInteraction = localInteractionType == null ? null : ownElement.GetComponent(localInteractionType);
                    if (localInteraction == null)
                        Debug.LogWarning("[FC VITO BUTTONS] Kein LocalInteraction auf " + path);
                    elements++;
                }
            }
            // Bei bereits vorhandenen SeatFilters ist die vom Export verlorene
            // Seat-Referenz der häufigste Grund für CanUse=false, obwohl die
            // sichtbare Taste einwandfrei mit LocalInteraction versehen ist.
            if (seatFilterType != null)
            {
                FieldInfo field = FCVitoFindPrivateField(seatFilterType, "seat");
                FieldInfo must = FCVitoFindPrivateField(seatFilterType, "mustBeOnSeat");
                foreach (Component filter in vito.GetComponentsInChildren(seatFilterType, true))
                {
                    string path = FCVitoRelativePath(vito.transform, filter.transform);
                    Component native = nef.transform.Find(path)?.GetComponent(seatFilterType);
                    if (native == null || field == null) continue;
                    must?.SetValue(filter, must.GetValue(native));
                    Component nativeSeat = field.GetValue(native) as Component;
                    Component localSeat = FCVitoResolveOwnComponent(vito, nef, nativeSeat);
                    if (localSeat == null)
                    {
                        // Donor-Referenz fehlt ebenfalls: bei Cockpit-Buttons
                        // ausschließlich den lokalen Fahrersitz als Ziel nutzen.
                        if (!path.Contains("Cockpit")) continue;
                        Type seatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
                        localSeat = seatType == null ? null :
                            vito.transform.Find("Seats/Driver/Driver_Seat")?.GetComponent(seatType);
                    }
                    if (localSeat == null) continue;
                    field.SetValue(filter, localSeat);
                    seatFilters++;
                    Debug.Log("[FC VITO BUTTONS] SeatFilter " + path + " => " +
                        FCVitoRelativePath(vito.transform, localSeat.transform));
                }
            }
            Debug.Log("[FC VITO BUTTONS] Native Panels=" + panels +
                " Elemente=" + elements + " Gruppen=" + groups +
                " SeatFilter=" + seatFilters + " (NEF nur als Vorlage)");
        }

        private static object FCVitoCloneLightSoundGroup(object source)
        {
            if (source == null) return null;
            MethodInfo shallow = AccessTools.Method(typeof(object), "MemberwiseClone");
            if (shallow == null) return null;
            object copy = shallow.Invoke(source, null);
            FieldInfo arrField = FCVitoFindPrivateField(source.GetType(), "elements");
            Array entries = arrField?.GetValue(source) as Array;
            if (arrField != null && entries != null)
            {
                Array copied = (Array)entries.Clone();
                for (int i = 0; i < copied.Length; i++)
                {
                    object element = copied.GetValue(i);
                    if (element != null && !element.GetType().IsValueType)
                        copied.SetValue(shallow.Invoke(element, null), i);
                }
                arrField.SetValue(copy, copied);
            }
            return copy;
        }

        private static void FCVitoImproveCarCamera(GameObject vito, GameObject nef)
        {
            Type type = AccessTools.TypeByName("com.crenetic.Notruf2019.Game.GameCameraCarTarget");
            if (type == null) return;
            Component own = vito.transform.Find("CAM")?.GetComponent(type);
            Component original = nef.transform.Find("CAM")?.GetComponent(type);
            if (own == null) return;
            FieldInfo max = FCVitoFindPrivateField(type, "maxDistance");
            FieldInfo min = FCVitoFindPrivateField(type, "minDistance");
            FieldInfo offset = FCVitoFindPrivateField(type, "offset");
            if (max == null) { Debug.LogWarning("[FC VITO CAMERA] maxDistance fehlt."); return; }
            float previous = Convert.ToSingle(max.GetValue(own));
            float native = original == null ? previous : Convert.ToSingle(max.GetValue(original));
            // Native NEF-Ausrichtung erhalten. Nur die maximale Distanz vergrößern.
            if (original != null)
            {
                if (min != null) min.SetValue(own, min.GetValue(original));
                if (offset != null) offset.SetValue(own, offset.GetValue(original));
            }
            float newMax = Mathf.Max(Mathf.Max(previous, native), 11f);
            max.SetValue(own, newMax);
            Debug.Log("[FC VITO CAMERA] ThirdPerson Zoom " + previous +
                "m -> " + newMax + "m (Mausrad kann weiter herauszoomen)");
        }

        private static void FCVitoRestoreEmergencyMode(GameObject vito, GameObject nef)
        {
            Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
            if (carType == null) return;
            Component own = vito.GetComponent(carType);
            Component source = nef.GetComponent(carType);
            FieldInfo hasEm = FCVitoFindPrivateField(carType, "hasEmMode");
            if (own == null || source == null || hasEm == null) return;
            hasEm.SetValue(own, hasEm.GetValue(source));
            Debug.Log("[FC VITO EM] Car.hasEmMode=" + hasEm.GetValue(own) +
                " (NEF=" + hasEm.GetValue(source) + ")");
        }

        private static void FCVitoLogSeatEntranceGeometry(GameObject vito, GameObject nef)
        {
            Type seatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
            if (seatType == null) return;
            foreach (string path in new[] { "Seats/Driver/Driver_Seat", "Seats/Passenger_Front/Passenger_Seat" })
            {
                Component s = vito.transform.Find(path)?.GetComponent(seatType);
                Component n = nef.transform.Find(path)?.GetComponent(seatType);
                if (s == null || n == null) continue;
                FieldInfo mirror = FCVitoFindPrivateField(seatType, "mirrorAnimation");
                FieldInfo mode = FCVitoFindPrivateField(seatType, "seatMode");
                FieldInfo target = FCVitoFindPrivateField(seatType, "passengerTarget");
                Transform a = target?.GetValue(s) as Transform;
                Transform b = target?.GetValue(n) as Transform;
                // Animationsziel muss in derselben lokalen Drehung wie beim NEF
                // liegen. Die bereits korrekt justierte Sitzposition bleibt erhalten.
                if (a != null && b != null &&
                    Quaternion.Angle(a.localRotation, b.localRotation) > 0.5f)
                {
                    a.localRotation = b.localRotation;
                    Debug.Log("[FC VITO ENTER] Sitz-Zielrotation auf native NEF-Achse korrigiert: " + path);
                }
                Debug.Log("[FC VITO ENTER] " + path +
                    " mode=" + mode?.GetValue(s) + "/NEF=" + mode?.GetValue(n) +
                    " mirror=" + mirror?.GetValue(s) + "/NEF=" + mirror?.GetValue(n) +
                    " targetRot=" + (a == null ? "NULL" : a.localEulerAngles.ToString()) +
                    "/NEF=" + (b == null ? "NULL" : b.localEulerAngles.ToString()) +
                    " targetPos=" + (a == null ? "NULL" : a.localPosition.ToString()) +
                    "/NEF=" + (b == null ? "NULL" : b.localPosition.ToString()));
            }
        }

        // Der originale Shortcut setzt EMState zusaetzlich zur Blaulicht-Maske.
        // Cockpitbuttons schalten dagegen nur die Lichtmaske; ohne EMState
        // erkennt die OpenWorld-KI kein herannahendes Einsatzfahrzeug.
        private static void FCVitoLightMaskPostfix(object __instance, int mask)
        {
            try
            {
                Component controller = __instance as Component;
                if (controller == null) return;
                // Sehr billiger Filter fuer alle anderen Fahrzeuge, bevor
                // Reflection/Maskenberechnung ausgefuehrt wird.
                Transform vitoRoot = null;
                for (Transform t = controller.transform; t != null; t = t.parent)
                    if (t.name == "POL_VITO_FC" || t.name.StartsWith("POL_VITO_FC(", StringComparison.Ordinal))
                    { vitoRoot = t; break; }
                if (vitoRoot == null) return;
                Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                if (carType == null) return;
                Component car = vitoRoot.GetComponent(carType);
                if (car == null) return;
                Type type = controller.GetType();
                MethodInfo index = AccessTools.Method(type, "GetLightIndex", new[] { typeof(string) });
                if (index == null) return;
                int blueMask = 0;
                foreach (string name in new[] { "Blaulicht", "Heckblaulicht", "Frontblitzer", "Frontblitzer_Seitlich" })
                {
                    int id = Convert.ToInt32(index.Invoke(controller, new object[] { name }));
                    if (id >= 0 && id < 31) blueMask |= 1 << id;
                }
                if (blueMask == 0) return;
                bool blueOn = (mask & blueMask) != 0;
                PropertyInfo hasEm = AccessTools.Property(carType, "HasEmMode");
                PropertyInfo infoField = AccessTools.Property(carType, "Info");
                object info = infoField?.GetValue(car, null);
                if (hasEm != null && !Convert.ToBoolean(hasEm.GetValue(car, null))) return;
                if (info == null) return; // AIDriver.Start initialisiert Info spaeter.
                PropertyInfo em = AccessTools.Property(carType, "EMState");
                bool currently = em != null && Convert.ToBoolean(em.GetValue(car, null));
                if (em != null && em.CanWrite && currently != blueOn)
                {
                    em.SetValue(car, blueOn, null);
                    Debug.Log("[FC VITO EM] Sonderfahrt " + (blueOn ? "AN" : "AUS") +
                        " | TrafficAI-Einsatzstatus ueber Car.Info gesetzt");
                }
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO EM] Statusabgleich: " + ex.GetBaseException().Message); }
        }

        private static void FCVitoDriverStartPostfix(object __instance)
        {
            try
            {
                Component driver = __instance as Component;
                if (driver == null || !(driver.gameObject.name == "POL_VITO_FC" ||
                        driver.gameObject.name.StartsWith("POL_VITO_FC(", StringComparison.Ordinal))) return;
                Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                Type controllerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
                Component car = carType == null ? null : driver.GetComponent(carType);
                Component lights = controllerType == null ? null : driver.GetComponentInChildren(controllerType);
                if (car == null || lights == null) return;
                PropertyInfo maskProp = AccessTools.Property(controllerType, "Mask");
                int mask = maskProp == null ? 0 : Convert.ToInt32(maskProp.GetValue(lights, null));
                FCVitoLightMaskPostfix(lights, mask);
                Debug.Log("[FC VITO EM] AIDriver.Start => Car.Info=" +
                    (AccessTools.Property(carType, "Info")?.GetValue(car, null) != null) +
                    " hasEmMode=" + AccessTools.Property(carType, "HasEmMode")?.GetValue(car, null));
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO EM] Driver-Start: " + ex.GetBaseException().Message); }
        }

        // PERFORMANCE: Der vorherige 1-Sekunden-Timer hat jedes Mal ALLE Panels
        // und Buttons mit Reflection durchlaufen und UpdateState() fuer jede Taste
        // aufgerufen. Das erzeugte einen reproduzierbaren Ruckler pro Sekunde.
        // Der native CarPanelController.Update verarbeitet Motorzustandswechsel
        // bereits selbst und EventUpdate reagiert auf Licht-/Soundmaskenwechsel.
        // Daher nur initial und bei einem geaenderten Motorzustand nachbessern.
        // Alle funktionierenden Bindungen bleiben unveraendert.
        private static readonly Dictionary<int, int> fcVitoPanelLastMotorStates = new Dictionary<int, int>();
        private static FieldInfo fcVitoPanelEngineStateField;

        private static void FCVitoPanelUpdatePostfix(object __instance)
        {
            try
            {
                Component controller = __instance as Component;
                if (controller == null) return;
                Transform root = controller.transform;
                if (root.name != "POL_VITO_FC" && !root.name.StartsWith("POL_VITO_FC(", StringComparison.Ordinal)) return;

                // Das originale Update() hat engineState unmittelbar vor diesem
                // Harmony-Postfix gesetzt. Ein Feldwertvergleich ist wesentlich
                // billiger als ein kompletter GetComponentsInChildren-Scan.
                if (fcVitoPanelEngineStateField == null)
                    fcVitoPanelEngineStateField = FCVitoFindPrivateField(controller.GetType(), "engineState");
                object rawState = fcVitoPanelEngineStateField?.GetValue(controller);
                int state = rawState == null ? int.MinValue : Convert.ToInt32(rawState);
                int id = controller.GetInstanceID();
                int previous;
                bool initial = !fcVitoPanelLastMotorStates.TryGetValue(id, out previous);
                if (!initial && previous == state) return;
                fcVitoPanelLastMotorStates[id] = state;

                // Einmalige Korrektur beim Spawn und danach nur bei START/RUNNING/STOP.
                FCVitoRepairRunningPanel(controller, initial);
                Debug.Log("[FC VITO BUTTON PERF] " + (initial ? "Initialisierung" : "Motorzustandswechsel") +
                    " | state=" + state + " | KEIN periodischer Panel-Scan mehr");
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO BUTTON LIVE] " + ex.GetBaseException().Message); }
        }

        private static void FCVitoRepairRunningPanel(Component controller, bool first)
        {
            GameObject vito = controller.gameObject;
            Type panelType = AccessTools.TypeByName("LocalPanel.CarPanel");
            Type elementType = AccessTools.TypeByName("LocalPanel.PanelElement");
            Type lightButtonType = AccessTools.TypeByName("LocalPanel.LightSoundButton");
            Type seatFilterType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.SeatFilter");
            Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
            if (panelType == null || elementType == null || carType == null) return;
            Component car = vito.GetComponent(carType);
            if (car == null) return;
            object state = AccessTools.Property(carType, "MotorState")?.GetValue(car, null);
            bool running = state != null && string.Equals(state.ToString(), "RUNNING", StringComparison.OrdinalIgnoreCase);
            Array nativePanels = FCVitoFindPrivateField(controller.GetType(), "panels")?.GetValue(controller) as Array;
            Component[] allPanels = vito.GetComponentsInChildren(panelType, true);
            if (nativePanels == null || nativePanels.Length == 0)
            {
                // Prefab-Panel-Cache wurde beim Start nicht aufgebaut.
                // Einmalig das ORIGINAL-Setup nachholen, keine eigenen Knopfscripts.
                AccessTools.Method(controller.GetType(), "Setup")?.Invoke(controller, null);
                nativePanels = FCVitoFindPrivateField(controller.GetType(), "panels")?.GetValue(controller) as Array;
                if (first) Debug.LogWarning("[FC VITO BUTTON LIVE] Leerer Panel-Cache: Native Setup nachgeholt; Panels=" +
                    (nativePanels == null ? -1 : nativePanels.Length));
            }
            Type lightType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
            Type soundType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarSoundController");
            Component lightController = lightType == null ? null :
                vito.GetComponentInChildren(lightType, true);
            Component soundController = soundType == null ? null :
                vito.GetComponentInChildren(soundType, true);
            int lightMask = FCVitoReadMask(lightController);
            int soundMask = FCVitoReadMask(soundController);
            Component driver = null;
            Type seatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
            if (seatType != null) driver = vito.transform.Find("Seats/Driver/Driver_Seat")?.GetComponent(seatType);
            int buttons = 0, disabled = 0, corrected = 0;
            foreach (Component panel in allPanels)
            {
                foreach (Component button in panel.GetComponentsInChildren(elementType, true))
                {
                    if (lightButtonType == null || !lightButtonType.IsInstanceOfType(button)) continue;
                    buttons++;
                    FieldInfo parent = FCVitoFindPrivateField(elementType, "parentPanel");
                    if (parent != null && !ReferenceEquals(parent.GetValue(button), panel))
                    { parent.SetValue(button, panel); corrected++; }
                    Component filter = seatFilterType == null ? null : button.GetComponent(seatFilterType);
                    if (filter != null && driver != null)
                    {
                        FieldInfo seatField = FCVitoFindPrivateField(seatFilterType, "seat");
                        Component assigned = seatField?.GetValue(filter) as Component;
                        if (seatField != null && (assigned == null || !assigned.transform.IsChildOf(vito.transform)))
                        { seatField.SetValue(filter, driver); corrected++; }
                    }
                    Collider collider = button.GetComponent<Collider>();
                    Component localInteractionForState = button.GetComponent("LocalInteraction");
                    object busy = localInteractionForState == null ? null :
                        AccessTools.Property(localInteractionForState.GetType(), "IsBusy")?.GetValue(localInteractionForState, null);
                    if (running && !(busy is bool b && b))
                    {
                        // Den nativen PanelState mit dem aktuellen Maskenzustand
                        // auffrischen. Dadurch aktiviert PanelElement den Collider.
                        AccessTools.Method(elementType, "UpdateState")?.Invoke(button,
                            new object[] { true, lightMask, soundMask, 0 });
                    }
                    if (collider != null && !collider.enabled) disabled++;
                    if (first)
                    {
                        FieldInfo groupField = FCVitoFindPrivateField(button.GetType(), "lightgroup");
                        object group = groupField?.GetValue(button);
                        int change = group == null ? -1 :
                            Convert.ToInt32(AccessTools.Property(group.GetType(), "ChangeMask")?.GetValue(group, null) ?? -1);
                        Component localInteraction = button.GetComponent("LocalInteraction");
                        Debug.Log("[FC VITO BUTTON LIVE] " + FCVitoRelativePath(vito.transform, button.transform) +
                            " layer=" + button.gameObject.layer + " collider=" + (collider == null ? "NULL" : collider.enabled.ToString()) +
                            " localInteraction=" + (localInteraction != null) + " lightMask=" + change +
                            " seat=" + (filter == null ? "KEIN_FILTER" :
                                (FCVitoFindPrivateField(seatFilterType, "seat")?.GetValue(filter) as Component)?.name ?? "NULL"));
                    }
                }
            }
            if (first || corrected > 0 || (running && disabled > 0))
                Debug.Log("[FC VITO BUTTON LIVE] running=" + running + " panels=" + allPanels.Length +
                    " buttons=" + buttons + " disabled=" + disabled + " repariert=" + corrected);
        }

        private static int FCVitoReadMask(Component controller)
        {
            if (controller == null) return 0;
            object raw = AccessTools.Property(controller.GetType(), "Mask")?.GetValue(controller, null);
            return raw == null ? 0 : Convert.ToInt32(raw);
        }

        private static void FCVitoInstallPanelAndEmergencyPatches(Harmony harmony)
        {
            Type controller = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
            MethodInfo update = controller == null ? null : AccessTools.Method(controller, "UpdateRemote", new[] { typeof(int) });
            MethodInfo prefix = AccessTools.Method(typeof(ModMenu), nameof(FCVitoLightMaskPostfix));
            if (update != null && prefix != null)
                harmony.Patch(update, postfix: new HarmonyMethod(prefix));
            Type driverType = AccessTools.TypeByName("AIDriver");
            MethodInfo start = driverType == null ? null : AccessTools.Method(driverType, "Start");
            MethodInfo driverPostfix = AccessTools.Method(typeof(ModMenu), nameof(FCVitoDriverStartPostfix));
            if (start != null && driverPostfix != null)
                harmony.Patch(start, postfix: new HarmonyMethod(driverPostfix));
            // Direkt nach dem nativen Panel-Update nur die Vito-eigenen Tasten
            // auf fehlende Initialisierung pruefen. Nicht bei anderen Fahrzeugen.
            Type nativePanel = AccessTools.TypeByName("LocalPanel.CarPanelController");
            MethodInfo panelUpdate = nativePanel == null ? null : AccessTools.Method(nativePanel, "Update");
            MethodInfo panelRepair = AccessTools.Method(typeof(ModMenu), nameof(FCVitoPanelUpdatePostfix));
            if (panelUpdate != null && panelRepair != null)
                harmony.Patch(panelUpdate, postfix: new HarmonyMethod(panelRepair));
            Debug.Log("[FC VITO BUTTON PATCH] Native CarPanelController.Update-Reparatur installiert=" +
                (panelUpdate != null && panelRepair != null));
            Debug.Log("[FC VITO EM] native UpdateRemote/AIDriver.Start Hook installiert: " +
                (update != null) + "/" + (start != null));
        }

        // =========================================================================
        // VITO-FINISHING: gruene Interaktionskonturen, Cockpit-UI, Lenkrad und
        // dynamischer Blaulicht-Schein. KEINE neuen Fahrzeug-/Gate-Komponenten.
        // Der native NEF ist immer nur eine lesende Vorlage. Alle Referenzen, die
        // gesetzt werden, zeigen auf Elemente des POL_VITO_FC selbst.
        // =========================================================================
        private static FieldInfo FCVitoFindPrivateField(Type type, string name)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(name, BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }

        private static Component FCVitoResolveOwnComponent(GameObject vito, GameObject nef,
            Component original)
        {
            if (original == null) return null;
            Transform source = original.transform;
            if (source != nef.transform && !source.IsChildOf(nef.transform)) return null;
            Transform own = vito.transform.Find(FCVitoRelativePath(nef.transform, source));
            if (own == null) return null;
            Component[] originList = source.GetComponents(original.GetType());
            Component[] ownList = own.GetComponents(original.GetType());
            int index = Array.IndexOf(originList, original);
            return index >= 0 && index < ownList.Length ? ownList[index] : null;
        }

        // InteractiveObject<T,I>.Awake() bildet die Highlight-Meshliste einmalig
        // aus dem privaten Feld 'highLight'. Fehlt die Referenz im exportierten
        // AssetBundle, gibt es zwar Interaktion aber KEINEN gruenen Rahmen.
        // Deshalb highLight VOR Instantiate/Awake lokal setzen.
        private static void FCVitoRestoreInteractionHighlights(GameObject vito, GameObject nef)
        {
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            Type seatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
            int assigned = 0;
            string[] gatePaths = { "Seats/Driver", "Seats/Passenger_Front", "Visuals/Backdoor",
                "Visuals/SlideDoor_L", "Visuals/SlideDoor_R" };
            string[] visualPaths = { "Visuals/Door_L/door_L_LOD0",
                "Visuals/Door_R/door_R_LOD0", "Visuals/Backdoor/Backdoor_LOD0",
                "Visuals/SlideDoor_L/slideDoor_L_LOD0", "Visuals/SlideDoor_R/slideDoor_R_LOD0" };
            for (int i = 0; i < gatePaths.Length; i++)
            {
                if (gateType != null)
                {
                    Transform node = vito.transform.Find(gatePaths[i]);
                    Transform nativeNode = nef.transform.Find(gatePaths[i]);
                    Component target = node == null ? null : node.GetComponent(gateType);
                    Component donor = nativeNode == null ? null : nativeNode.GetComponent(gateType);
                    if (FCVitoSetHighlight(vito, nef, target, donor, visualPaths[i])) assigned++;
                }
            }
            // Der gruene Sitzumriss wird separat vom Gate gezeichnet. Bei diesem
            // NEF sind die Sitzobjekte selbst ohne sichtbares Mesh; als Auswahl-
            // geometie dient deshalb das eigene Tuer-LOD0 statt eines Fremdmeshs.
            if (seatType != null)
            {
                string[] seatPaths = { "Seats/Driver/Driver_Seat",
                    "Seats/Passenger_Front/Passenger_Seat" };
                for (int i = 0; i < seatPaths.Length; i++)
                {
                    Transform node = vito.transform.Find(seatPaths[i]);
                    Transform donorNode = nef.transform.Find(seatPaths[i]);
                    Component target = node == null ? null : node.GetComponent(seatType);
                    Component donor = donorNode == null ? null : donorNode.GetComponent(seatType);
                    if (FCVitoSetHighlight(vito, nef, target, donor, visualPaths[i])) assigned++;
                }
            }
            Debug.Log("[FC VITO HIGHLIGHT] Gesicherte eigene Highlight-Mesh-Ziele=" +
                assigned + "/7; original NEF unveraendert.");
        }

        private static bool FCVitoSetHighlight(GameObject vito, GameObject nef,
            Component target, Component donor, string fallbackPath)
        {
            if (target == null) return false;
            FieldInfo field = FCVitoFindPrivateField(target.GetType(), "highLight");
            if (field == null) return false;
            GameObject current = field.GetValue(target) as GameObject;
            GameObject resolved = null;
            // Native Referenz bevorzugen – aber nur als entsprechendes Vito-Objekt.
            if (donor != null)
            {
                GameObject original = field.GetValue(donor) as GameObject;
                if (original != null && (original.transform == nef.transform ||
                    original.transform.IsChildOf(nef.transform)))
                {
                    string sourcePath = FCVitoRelativePath(nef.transform, original.transform);
                    Transform own = vito.transform.Find(sourcePath);
                    if (own != null && own.transform != vito.transform &&
                        own.GetComponentsInChildren<MeshFilter>(true).Length > 0 &&
                        own.GetComponentsInChildren<MeshFilter>(true).Length <= 3)
                        resolved = own.gameObject;
                }
            }
            if (resolved == null)
            {
                Transform local = vito.transform.Find(fallbackPath);
                if (local != null && local.GetComponent<MeshFilter>() != null)
                    resolved = local.gameObject;
            }
            // Ein bereits korrektes Vito-Highlight nicht durch einen Fallback
            // ueberschreiben. Nur NULL, fremde oder meshlose Referenzen reparieren.
            bool currentIsOwn = current != null &&
                (current.transform == vito.transform || current.transform.IsChildOf(vito.transform));
            if (currentIsOwn && current.transform != vito.transform &&
                current.GetComponentsInChildren<MeshFilter>(true).Length > 0 &&
                current.GetComponentsInChildren<MeshFilter>(true).Length <= 3)
                resolved = current;
            if (resolved == null) {
                Debug.LogWarning("[FC VITO HIGHLIGHT] Kein Mesh fuer " + target.name);
                return false;
            }
            if (!ReferenceEquals(field.GetValue(target), resolved)) field.SetValue(target, resolved);
            Debug.Log("[FC VITO HIGHLIGHT] " + FCVitoRelativePath(vito.transform, target.transform) +
                " => " + FCVitoRelativePath(vito.transform, resolved.transform) +
                " meshes=" + resolved.GetComponentsInChildren<MeshFilter>(true).Length);
            return true;
        }

        // Im exportierten Vito sind Navi und Tacho vorhanden, doch die
        // serialisierten Unity-UI-Objektverweise (Tacho.target, ValueTarget,
        // Text.font, Image.sprite) koennen fehlen. Niemals UI von NEF instanziieren;
        // nur die eigenen existierenden UIs reparieren.
        private static void FCVitoRestoreCockpitUI(GameObject vito, GameObject nef)
        {
            Type tachoType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.UI.Tacho");
            Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
            Component car = carType == null ? null : vito.GetComponent(carType);
            Component donorTacho = tachoType == null ? null :
                nef.transform.Find("Tacho/Background")?.GetComponent(tachoType);
            Component ownTacho = tachoType == null ? null :
                vito.transform.Find("Tacho/Background")?.GetComponent(tachoType);
            int repairedReferences = 0;
            if (ownTacho != null && car != null)
            {
                FieldInfo target = FCVitoFindPrivateField(tachoType, "target");
                if (target != null) { target.SetValue(ownTacho, car); repairedReferences++; }
                // ValueTarget ist eine normale serialisierte Hilfsklasse mit
                // display (Text) und pointer (TachoPointer). Sie darf NICHT
                // direkt aus dem NEF uebernommen werden – ihre Referenzen
                // muessen auf den Vito gemappt werden.
                foreach (string name in new[] { "Speed", "RPM", "Fuel", "Bar", "Temperature", "Voltage" })
                {
                    FieldInfo valueField = FCVitoFindPrivateField(tachoType, name);
                    if (valueField == null || donorTacho == null) continue;
                    object donorValue = valueField.GetValue(donorTacho);
                    if (donorValue == null) continue;
                    object ownValue = valueField.GetValue(ownTacho);
                    if (ownValue == null)
                    {
                        MethodInfo clone = typeof(object).GetMethod("MemberwiseClone",
                            BindingFlags.Instance | BindingFlags.NonPublic);
                        if (clone == null) continue;
                        ownValue = clone.Invoke(donorValue, null);
                        valueField.SetValue(ownTacho, ownValue);
                    }
                    foreach (string memberName in new[] { "display", "pointer" })
                    {
                        FieldInfo member = FCVitoFindPrivateField(valueField.FieldType, memberName);
                        Component original = member?.GetValue(donorValue) as Component;
                        Component local = FCVitoResolveOwnComponent(vito, nef, original);
                        if (local != null && member != null)
                        { member.SetValue(ownValue, local); repairedReferences++; }
                    }
                }
                foreach (string memberName in new[] { "Left", "Right", "gearLabel" })
                {
                    FieldInfo field = FCVitoFindPrivateField(tachoType, memberName);
                    Component original = donorTacho == null ? null : field?.GetValue(donorTacho) as Component;
                    Component local = FCVitoResolveOwnComponent(vito, nef, original);
                    if (local != null && field != null)
                    { field.SetValue(ownTacho, local); repairedReferences++; }
                }
            }
            // Der AssetBundle-Export verliert auch Zahlenwerte der Tachonadeln.
            // Tacho.SetCar() allein repariert NICHT TachoPointer.MinValue/MaxValue.
            FCVitoRestoreTachoPointerCalibration(vito, nef);
            foreach (string path in new[] { "Navi", "Tacho" })
            {
                Transform own = vito.transform.Find(path);
                Transform source = nef.transform.Find(path);
                if (own == null || source == null) {
                    Debug.LogWarning("[FC VITO UI] Fehlende UI-Gruppe: " + path);
                    continue;
                }
                // Die kopierte Fahrzeuggeometrie ist identisch. Die originalen
                // Cockpit-Canvas-Positionen/Ausrichtungen entsprechen deshalb
                // genau der vorgesehenen Einbauposition, kein GUI-Overlay.
                own.localPosition = source.localPosition;
                own.localRotation = source.localRotation;
                own.localScale = source.localScale;
                FCVitoRestoreUIGraphics(vito, nef, own, source);
                Debug.Log("[FC VITO UI] " + path + " active=" + own.gameObject.activeInHierarchy +
                    " pos=" + own.localPosition + " scale=" + own.localScale +
                    " canvas=" + (own.GetComponent("Canvas") != null));
            }
            Debug.Log("[FC VITO UI] Tacho=" + (ownTacho != null) +
                " VehicleTarget=" + (car != null) + " Referenzen=" + repairedReferences);
        }

        private static void FCVitoRestoreTachoPointerCalibration(GameObject vito, GameObject nef)
        {
            Type pointerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.UI.TachoPointer");
            if (pointerType == null) return;
            string[] names = { "PointerSpeed", "PointerRPM", "PointerFuel", "PointerBar" };
            int calibrated = 0;
            foreach (string name in names)
            {
                string path = "Tacho/Background/" + name;
                Component own = vito.transform.Find(path)?.GetComponent(pointerType);
                Component donor = nef.transform.Find(path)?.GetComponent(pointerType);
                if (own == null || donor == null) continue;
                FieldInfo min = FCVitoFindPrivateField(pointerType, "MinValue");
                FieldInfo max = FCVitoFindPrivateField(pointerType, "MaxValue");
                if (min == null || max == null) continue;
                float nativeMin = Convert.ToSingle(min.GetValue(donor));
                float nativeMax = Convert.ToSingle(max.GetValue(donor));
                if (nativeMax <= nativeMin)
                {
                    Debug.LogWarning("[FC VITO TACHO] " + name + " NEF-Kalibrierung ungueltig: " + nativeMin + "/" + nativeMax);
                    continue;
                }
                foreach (string fieldName in new[] { "MinValue", "MaxValue", "MinAngle", "MaxAngle" })
                {
                    FieldInfo field = FCVitoFindPrivateField(pointerType, fieldName);
                    if (field != null) field.SetValue(own, field.GetValue(donor));
                }
                calibrated++;
                Debug.Log("[FC VITO TACHO] " + name + " Wert=" + nativeMin + ".." + nativeMax +
                    " Winkel=" + FCVitoFindPrivateField(pointerType, "MinAngle")?.GetValue(own) +
                    ".." + FCVitoFindPrivateField(pointerType, "MaxAngle")?.GetValue(own));
            }
            Debug.Log("[FC VITO TACHO] Kalibrierte Nadeln=" + calibrated + "/" + names.Length);
        }

        private static void FCVitoRestoreUIGraphics(GameObject vito, GameObject nef,
            Transform ownRoot, Transform sourceRoot)
        {
            // Explizite UI-Typnamen: ein beliebiger Spieltyp namens "Text"
            // oder "Image" waere ansonsten ein falscher Reflection-Treffer.
            Type imageType = AccessTools.TypeByName("UnityEngine.UI.Image");
            Type textType = AccessTools.TypeByName("UnityEngine.UI.Text");
            Type canvasType = AccessTools.TypeByName("UnityEngine.Canvas");
            if (canvasType != null)
            {
                Component ownCanvas = ownRoot.GetComponent(canvasType);
                if (ownCanvas is Behaviour b) b.enabled = true;
            }
            foreach (Transform source in sourceRoot.GetComponentsInChildren<Transform>(true))
            {
                string rel = FCVitoRelativePath(sourceRoot, source);
                Transform own = rel.Length == 0 ? ownRoot : ownRoot.Find(rel);
                if (own == null) continue;
                own.gameObject.layer = source.gameObject.layer;
                if (imageType != null)
                    FCVitoRestoreMissingUnityUIProperty(source.GetComponent(imageType),
                        own.GetComponent(imageType), "sprite");
                if (textType != null)
                    FCVitoRestoreMissingUnityUIProperty(source.GetComponent(textType),
                        own.GetComponent(textType), "font");
            }
        }

        private static void FCVitoRestoreMissingUnityUIProperty(Component donor,
            Component own, string memberName)
        {
            if (donor == null || own == null) return;
            PropertyInfo property = own.GetType().GetProperty(memberName,
                BindingFlags.Public | BindingFlags.Instance);
            if (property == null || !property.CanWrite) return;
            object current = property.GetValue(own, null);
            object original = property.GetValue(donor, null);
            if (current is UnityEngine.Object exists && exists != null) return;
            if (original is UnityEngine.Object fallback && fallback != null)
                property.SetValue(own, original, null);
        }

        // Original-SteeringWheel.Update: rotateAroundZ bestimmt, ob mit Z
        // (typische Fahrzeug-Lenkradachse) statt mit lokaler Y-Achse rotiert
        // wird. Der Export kann bool und wheelSteerScale zuruecksetzen.
        private static void FCVitoRestoreNativeSteering(GameObject vito, GameObject nef)
        {
            Type wheelType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.SteeringWheel");
            Transform ownNode = vito.transform.Find("Visuals/Steeringwheel");
            Transform nativeNode = nef.transform.Find("Visuals/Steeringwheel");
            Component own = wheelType == null ? null : ownNode?.GetComponent(wheelType);
            Component donor = wheelType == null ? null : nativeNode?.GetComponent(wheelType);
            if (own == null || donor == null) {
                Debug.LogWarning("[FC VITO STEERING] Steuerkomponente fehlt auf Vito oder NEF.");
                return;
            }
            foreach (string name in new[] { "wheelSteerScale", "rotateAroundZ" })
            {
                FieldInfo field = FCVitoFindPrivateField(wheelType, name);
                if (field != null) field.SetValue(own, field.GetValue(donor));
            }
            // Pivot/Anfangswinkel muss vor SteeringWheel.Awake gesetzt werden,
            // denn dort wird initRotation gespeichert. Die sichtbaren LOD-Meshes
            // selbst und ihre Positionen werden nicht veraendert.
            ownNode.localRotation = nativeNode.localRotation;
            Debug.Log("[FC VITO STEERING] wheelSteerScale=" +
                FCVitoFindPrivateField(wheelType, "wheelSteerScale")?.GetValue(own) +
                " rotateAroundZ=" + FCVitoFindPrivateField(wheelType, "rotateAroundZ")?.GetValue(own) +
                " pivotRotation=" + ownNode.localEulerAngles);
        }

        // Das eigentliche Blaulicht am Dach funktioniert schon. Der blaue
        // Lichtschein auf der Strasse wird jedoch durch CarDynamicLight.Update
        // und dessen sourceLights[] erzeugt. Im exportierten Vito ist das Array
        // oft NULL/leer; die sichtbaren CarLightCurve-Meshes koennen trotzdem
        // normal blinken. Vor Awake exakt auf Vito-eigene Quellen abbilden.
        private static void FCVitoRestoreNativeBlueLightSource(GameObject vito, GameObject nef)
        {
            Type dynamicType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarDynamicLight");
            Type lightType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLight");
            if (dynamicType == null || lightType == null) return;
            FieldInfo sourcesField = FCVitoFindPrivateField(dynamicType, "sourceLights");
            if (sourcesField == null) return;
            int bound = 0;
            foreach (Component own in vito.GetComponentsInChildren(dynamicType, true))
            {
                string rel = FCVitoRelativePath(vito.transform, own.transform);
                Component donor = nef.transform.Find(rel)?.GetComponent(dynamicType);
                if (donor == null) continue;
                Array original = sourcesField.GetValue(donor) as Array;
                var localSources = new List<Component>();
                bool valid = original != null && original.Length > 0;
                if (valid)
                {
                    foreach (object entry in original)
                    {
                        Component local = FCVitoResolveOwnComponent(vito, nef, entry as Component);
                        if (local == null || !lightType.IsInstanceOfType(local))
                        { valid = false; break; }
                        localSources.Add(local);
                    }
                }
                if (!valid)
                {
                    // Falls auch die alte NEF-AssetBundle-Serialisierung bei
                    // CarDynamicLight leer ist, die bekannten, nachweislich
                    // funktionierenden Blaulicht-Gruppen des EIGENEN Vito nehmen.
                    localSources.Clear();
                    foreach (string lightName in new[] { "CarLight_Blaulicht_L", "CarLight_Blaulicht_R",
                        "CarLight_Heckblaulicht_L", "CarLight_Heckblaulicht_R" })
                    {
                        Transform node = vito.transform.Find(
                            "LightSignals/Controllable/Blaulicht/" + lightName);
                        Component light = node == null ? null : node.GetComponent(lightType);
                        if (light != null) localSources.Add(light);
                    }
                    Debug.LogWarning("[FC VITO BLUE GLOW] NEF-Source-Array nicht abbildbar, " +
                        "nutze " + localSources.Count + " eigene Blaulichtquellen.");
                }
                if (localSources.Count == 0) continue;
                Array mapped = Array.CreateInstance(lightType, localSources.Count);
                for (int i = 0; i < localSources.Count; i++) mapped.SetValue(localSources[i], i);
                sourcesField.SetValue(own, mapped);
                foreach (string name in new[] { "localOffset", "intensityScale" })
                {
                    FieldInfo field = FCVitoFindPrivateField(dynamicType, name);
                    if (field != null) field.SetValue(own, field.GetValue(donor));
                }
                // Die originale UnityEngine.Light-Komponente ist im Prefab
                // vorhanden. Farbe/Reichweite kopieren, nicht neu erzeugen.
                // Zugriff ueber Reflection, ohne neue Compile-Referenz.
                Component ownLight = own.GetComponent("Light");
                Component donorLight = donor.GetComponent("Light");
                if (ownLight != null && donorLight != null)
                {
                    foreach (string name in new[] { "color", "range", "renderMode", "shadows", "cullingMask" })
                    {
                        PropertyInfo property = ownLight.GetType().GetProperty(name,
                            BindingFlags.Public | BindingFlags.Instance);
                        if (property != null && property.CanWrite)
                            property.SetValue(ownLight, property.GetValue(donorLight, null), null);
                    }
                }
                bound++;
                Debug.Log("[FC VITO BLUE GLOW] " + rel + " Quellen=" + mapped.Length +
                    " UnityLight=" + (ownLight != null));
            }
            Debug.Log("[FC VITO BLUE GLOW] Dynamische NEF-Blaulichtquellen verbunden=" + bound);
        }

        // Laufzeitinspektion: NEF/Vito-Referenzen vergleichen, NICHT veraendern.
        // Besonders relevant: InteractiveProxy.seat, Gate.gateAnimation und Animation-Clips.
        private static void FCVitoInspectNative(GameObject vito, GameObject nef, string phase)
        {
            if (vito == null || !vito.name.StartsWith("POL_VITO_FC", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                Debug.Log("[FC VITO INSPECT] ==== " + phase + " ==== instance=" + vito.GetInstanceID() +
                    " position=" + vito.transform.position + " nef=" + (nef == null ? "FEHLT" : nef.name));
                foreach (string side in new[] { "Driver", "Passenger_Front" })
                {
                    string gatePath = "Seats/" + side;
                    string visualPath = "Visuals/" + (side == "Driver" ? "Door_L" : "Door_R");
                    FCVitoInspectDoor(vito, nef, gatePath, visualPath, phase);
                }
                foreach (string path in new[] { "Visuals/Backdoor", "Visuals/SlideDoor_L", "Visuals/SlideDoor_R" })
                    FCVitoInspectDoor(vito, nef, path, path, phase);
                FCVitoInspectLights(vito, nef, phase);
            }
            catch (Exception e) { Debug.LogError("[FC VITO INSPECT] " + phase + " Fehler: " + e); }
        }

        private static void FCVitoInspectDoor(GameObject vito, GameObject nef, string gatePath, string visualPath, string phase)
        {
            try
            {
                Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
                Type doorType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Door");
                Type proxyType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.InteractiveProxy");
                if (gateType == null || doorType == null) { Debug.LogWarning("[FC VITO INSPECT DOOR] Typ Gate/Door fehlt"); return; }
                Transform ownNode = vito.transform.Find(gatePath);
                Transform srcNode = nef == null ? null : nef.transform.Find(gatePath);
                Component gate = ownNode == null ? null : ownNode.GetComponent(gateType);
                Component original = srcNode == null ? null : srcNode.GetComponent(gateType);
                Transform visualNode = vito.transform.Find(visualPath);
                Animation animation = visualNode == null ? null : visualNode.GetComponent<Animation>();
                var fAnim = AccessTools.Field(doorType, "gateAnimation");
                var fOpen = AccessTools.Field(doorType, "animOpen");
                var fClose = AccessTools.Field(doorType, "animClose");
                var fContent = AccessTools.Field(gateType, "content");
                string oOpen = gate == null ? "" : fOpen?.GetValue(gate) as string ?? "";
                string oClose = gate == null ? "" : fClose?.GetValue(gate) as string ?? "";
                string nOpen = original == null ? "" : fOpen?.GetValue(original) as string ?? "";
                string nClose = original == null ? "" : fClose?.GetValue(original) as string ?? "";
                Animation linked = gate == null ? null : fAnim?.GetValue(gate) as Animation;
                Animation nativeLinked = original == null ? null : fAnim?.GetValue(original) as Animation;
                UnityEngine.Object content = gate == null ? null : fContent?.GetValue(gate) as UnityEngine.Object;
                UnityEngine.Object nativeContent = original == null ? null : fContent?.GetValue(original) as UnityEngine.Object;
                string linkedPath = linked == null ? "NULL" : FCVitoRelativePath(vito.transform, linked.transform);
                bool inside = linked == null || linked.transform == vito.transform || linked.transform.IsChildOf(vito.transform);
                string clips = "";
                if (linked != null)
                {
                    foreach (AnimationState state in linked) clips += (clips.Length == 0 ? "" : ",") + state.name;
                }
                string missing = linked == null ? "KEINE_ANIMATION" :
                    (!string.IsNullOrEmpty(oOpen) && linked[oOpen] == null ? "OPEN_CLIP_FEHLT " : "") +
                    (!string.IsNullOrEmpty(oClose) && linked[oClose] == null ? "CLOSE_CLIP_FEHLT" : "");
                string colliderInfo = ownNode == null ? "-" : FCVitoInspectCollider(ownNode);
                Debug.Log("[FC VITO INSPECT DOOR] " + phase + " " + gatePath + " gate=" + (gate != null) +
                    " NEFgate=" + (original != null) + " layer=" + (ownNode == null ? -1 : ownNode.gameObject.layer) +
                    " colliders=" + colliderInfo + " | open='" + oOpen + "' NEF='" + nOpen + "'" +
                    " close='" + oClose + "' NEF='" + nClose + "' | gateAnimation=" + linkedPath +
                    " local=" + inside + " nativeAnimation=" + (nativeLinked == null ? "NULL" : nativeLinked.name) +
                    " | visualAnimation=" + (animation == null ? "NULL" : animation.name) +
                    " clips=[" + clips + "] status=" + missing +
                    " | content=" + (content == null ? "NULL" : content.name) +
                    " nativeContent=" + (nativeContent == null ? "NULL" : nativeContent.name));
                if (visualNode != null && proxyType != null)
                {
                    Component proxy = visualNode.GetComponent(proxyType);
                    Component nativeProxy = nef == null ? null : nef.transform.Find(visualPath)?.GetComponent(proxyType);
                    FieldInfo seat = AccessTools.Field(proxyType, "seat");
                    FieldInfo interaction = AccessTools.Field(proxyType, "interaction");
                    UnityEngine.Object seatRef = proxy == null ? null : seat?.GetValue(proxy) as UnityEngine.Object;
                    UnityEngine.Object interactionRef = proxy == null ? null : interaction?.GetValue(proxy) as UnityEngine.Object;
                    Debug.Log("[FC VITO INSPECT PROXY] " + phase + " " + visualPath +
                        " proxy=" + (proxy != null) + " native=" + (nativeProxy != null) +
                        " layer=" + visualNode.gameObject.layer + " colliders=" + FCVitoInspectCollider(visualNode) +
                        " | seat=" + (seatRef == null ? "NULL" : seatRef.name) +
                        " NEFseat=" + (nativeProxy == null ? "NULL" : (seat?.GetValue(nativeProxy) as UnityEngine.Object)?.name ?? "NULL") +
                        " interaction=" + (interactionRef == null ? "NULL" : interactionRef.name));
                }
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO INSPECT DOOR] " + gatePath + " Fehler: " + ex.Message); }
        }

        private static string FCVitoInspectCollider(Transform t)
        {
            Collider[] cs = t.GetComponents<Collider>();
            if (cs.Length == 0) return "0";
            string result = "" + cs.Length;
            foreach (Collider c in cs)
                result += ":" + c.GetType().Name + "(enabled=" + c.enabled + ",trigger=" + c.isTrigger + ")";
            return result;
        }

        private static void FCVitoInspectLights(GameObject vito, GameObject nef, string phase)
        {
            try
            {
                Type lightType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLight");
                Type baseType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.AbstractLight");
                Type controllerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightController");
                if (lightType == null || baseType == null) { Debug.LogWarning("[FC VITO INSPECT LIGHT] CarLight/AbstractLight fehlt"); return; }
                FieldInfo typeField = AccessTools.Field(lightType, "lightType");
                FieldInfo meshField = AccessTools.Field(baseType, "lightMeshes");
                FieldInfo lightsField = AccessTools.Field(baseType, "lights");
                Component controller = controllerType == null ? null : vito.GetComponentInChildren(controllerType, true);
                MethodInfo namesMethod = controllerType == null ? null : AccessTools.Method(controllerType, "GetLightNames");
                string names = "not-ready";
                if (controller != null && namesMethod != null)
                {
                    try { names = string.Join(",", namesMethod.Invoke(controller, null) as string[] ?? new string[0]); }
                    catch { names = "not-initialized"; }
                }
                Debug.Log("[FC VITO INSPECT LIGHT] " + phase + " controller=" + (controller != null) + " groups=" + names);
                foreach (Component cl in vito.GetComponentsInChildren(lightType, true))
                {
                    string path = FCVitoRelativePath(vito.transform, cl.transform);
                    Transform sourceNode = nef == null ? null : nef.transform.Find(path);
                    Component nc = sourceNode == null ? null : sourceNode.GetComponent(lightType);
                    string currentGroup = typeField?.GetValue(cl) as string ?? "?";
                    string nativeGroup = nc == null ? "-" : typeField?.GetValue(nc) as string ?? "?";
                    Array meshes = meshField?.GetValue(cl) as Array;
                    Array nativeMeshes = nc == null ? null : meshField?.GetValue(nc) as Array;
                    Array lights = lightsField?.GetValue(cl) as Array;
                    int missing = 0, foreign = 0;
                    string meshPaths = "";
                    if (meshes != null) foreach (object item in meshes)
                    {
                        Component c = item as Component;
                        if (c == null) { missing++; continue; }
                        if (c.transform != vito.transform && !c.transform.IsChildOf(vito.transform)) foreign++;
                        if (meshPaths.Length < 180) meshPaths += (meshPaths.Length == 0 ? "" : ",") + FCVitoRelativePath(vito.transform, c.transform);
                    }
                    Debug.Log("[FC VITO INSPECT LIGHT] " + phase + " " + path +
                        " enabled=" + ((Behaviour)cl).enabled + " group=" + currentGroup + " NEF=" + nativeGroup +
                        " renderers=" + (meshes == null ? -1 : meshes.Length) + " NEF=" + (nativeMeshes == null ? -1 : nativeMeshes.Length) +
                        " missing=" + missing + " FOREIGN=" + foreign + " lights=" + (lights == null ? -1 : lights.Length) +
                        " targets=" + meshPaths);
                }
                foreach (string path in new[] { "Visuals/Main_body/Body_LOD0", "Visuals/Backdoor", "Visuals/Door_L", "Visuals/Door_R" })
                {
                    Transform t = vito.transform.Find(path);
                    if (t == null) continue;
                    foreach (Renderer r in t.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r.name != "Body_LOD0" && r.name.IndexOf("back", StringComparison.OrdinalIgnoreCase) < 0 &&
                            r.name.IndexOf("rear", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string emission = "";
                        foreach (Material m in r.sharedMaterials)
                        {
                            if (m == null) continue;
                            if (m.HasProperty("_EmissionColor")) emission += m.name + "=" + m.GetColor("_EmissionColor") + ";";
                        }
                        Debug.Log("[FC VITO INSPECT MATERIAL] " + phase + " " + FCVitoRelativePath(vito.transform, r.transform) +
                            " renderer=" + r.enabled + " emission=" + emission);
                    }
                }
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO INSPECT LIGHT] " + phase + " Fehler: " + ex.Message); }
        }

        private static string FCVitoRelativePath(Transform root, Transform child)
        {
            if (child == root) return "";
            var parts = new List<string>();
            for (Transform t = child; t != null && t != root; t = t.parent)
                parts.Insert(0, t.name);
            return string.Join("/", parts.ToArray());
        }

        // Setzt die serialisierte GPS-Referenz auf dem geladenen Vito-Prefab selbst.
        // Keine Aenderung an NEF oder anderen Fahrzeugen.
        private static bool FCVitoBindGpsOnPrefab(GameObject prefab)
        {
            if (prefab == null || !string.Equals(prefab.name, "POL_VITO_FC", StringComparison.Ordinal))
                return false;
            try
            {
                Transform navi = prefab.transform.Find("Navi");
                Transform rawNode = navi == null ? null : navi.Find("RawImage");
                if (navi == null || rawNode == null)
                {
                    Debug.LogError("[FC VITO GPS] Prefab-Pfade Navi/RawImage fehlen.");
                    return false;
                }
                Type gpsType = AccessTools.TypeByName("com.crenetic.Notruf2019.UI.GPS");
                if (gpsType == null)
                {
                    Debug.LogError("[FC VITO GPS] GPS-Typ fehlt.");
                    return false;
                }
                Component gps = navi.GetComponent(gpsType);
                FieldInfo mapField = AccessTools.Field(gpsType, "MapView");
                if (gps == null || mapField == null)
                {
                    Debug.LogError("[FC VITO GPS] GPS-Komponente oder MapView-Feld fehlen.");
                    return false;
                }
                Component map = rawNode.GetComponent(mapField.FieldType);
                if (map == null)
                {
                    Debug.LogError("[FC VITO GPS] RawImage-Komponente auf Navi/RawImage fehlt.");
                    return false;
                }
                if (!ReferenceEquals(mapField.GetValue(gps), map))
                    mapField.SetValue(gps, map);
                Debug.Log("[FC VITO GPS] Prefab-Mapping vor Instantiate: Navi/RawImage -> GPS.MapView OK");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError("[FC VITO GPS] Prefab-Mapping fehlgeschlagen: " + ex);
                return false;
            }
        }

        private Harmony? fcVitoWheelHarmony;
        private static int fcVitoWheelLogCount;
        private static int fcVitoPoliceExclusionLogCount;

        // Das bestehende FireControl-POL-System erkennt alle Namen mit "pol_"
        // als normales POL-Fahrzeug und erweitert deren Visuals mit POL_FC-Meshes.
        // Fuer POL_VITO_FC ist diese visuelle Nachruestung falsch: dadurch erscheint
        // ein zweiter Polizeiwagen INNERHALB des Vito. Den Filter ausschliesslich
        // fuer dieses eine separate Prefab abfangen; normales POL bleibt unveraendert.
        private static bool FCVitoExcludeFromLegacyPolicePrefix(Transform root, ref bool __result)
        {
            if (root == null) return true;
            string name = root.name;
            if (!string.Equals(name, "POL_VITO_FC", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("POL_VITO_FC(", StringComparison.OrdinalIgnoreCase))
                return true;
            __result = false;
            if (fcVitoPoliceExclusionLogCount++ < 8)
                Debug.Log("[FC VITO ISOLATION] POL_FC Visual-Merge fuer " + name +
                    " deaktiviert; normale POL-Fahrzeuge unveraendert.");
            return false;
        }

        // FCIsPolice kann als sehr kurze private Methode vom JIT inlined werden.
        // Daher auch den tatsaechlichen, grossen POL-Registrierungseintritt
        // abfangen: exakt fuer das eigenstaendige Vito, ohne normale POLs
        // oder andere Fahrzeuge zu beeinflussen.
        private static bool FCVitoSkipLegacyPoliceRegistration(Component controller)
        {
            if (controller == null) return true;
            Transform root = controller.transform;
            for (Transform node = root; node != null; node = node.parent)
                if (node.name == "POL_VITO_FC" ||
                    node.name.StartsWith("POL_VITO_FC(", StringComparison.OrdinalIgnoreCase))
                {
                    if (fcVitoPoliceExclusionLogCount++ < 12)
                        Debug.Log("[FC VITO ISOLATION] Altes POL-Visual-Merge bei " + node.name +
                            " blockiert; natives Vito-Licht bleibt aktiv.");
                    return false;
                }
            return true;
        }

        private static void FCVitoInstallPoliceIsolationPatch(Harmony harmony)
        {
            MethodInfo main = AccessTools.Method(typeof(ModMenu), "FCRegisterPoliceController",
                new Type[] { typeof(Component) });
            MethodInfo mainPrefix = AccessTools.Method(typeof(ModMenu),
                nameof(FCVitoSkipLegacyPoliceRegistration));
            if (main == null || mainPrefix == null)
                Debug.LogWarning("[FC VITO ISOLATION] POL-Registrierungsmethode fehlt; Isolation nicht moeglich.");
            else
            {
                harmony.Patch(main, prefix: new HarmonyMethod(mainPrefix));
                Debug.Log("[FC VITO ISOLATION] POL-Registrierung fuer Vito abgeschirmt; normale POLs unveraendert.");
            }
            // Zweite Sperre als Rueckfall fuer andere POL-Registrierungswege.
            MethodInfo filter = AccessTools.Method(typeof(ModMenu), "FCIsPolice",
                new Type[] { typeof(Transform) });
            MethodInfo prefix = AccessTools.Method(typeof(ModMenu),
                nameof(FCVitoExcludeFromLegacyPolicePrefix));
            if (filter != null && prefix != null)
                harmony.Patch(filter, prefix: new HarmonyMethod(prefix));
        }

        private void FCVitoInstallWheelPatch()
        {
            try
            {
                Type? wheelType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.WheelConnection");
                MethodInfo? awake = wheelType == null ? null : AccessTools.Method(wheelType, "Awake");
                MethodInfo? prefix = typeof(ModMenu).GetMethod(
                    nameof(FCVitoWheelAwakePrefix), BindingFlags.NonPublic | BindingFlags.Static);
                if (awake == null || prefix == null)
                {
                    Debug.LogWarning("[FC VITO] WheelConnection.Awake nicht auffindbar; Patch nicht installiert.");
                    return;
                }
                fcVitoDiagnosticOwner = this;
                fcVitoWheelHarmony = new Harmony("de.notruf112.firecontrol.vito.wheels");
                // Isolation separat: Ein Fehler in den anderen Partial-Dateien
                // darf niemals die funktionierende Radinitialisierung blockieren.
                try { FCVitoInstallPoliceIsolationPatch(fcVitoWheelHarmony); }
                catch (Exception isolationError)
                { Debug.LogError("[FC VITO ISOLATION] Patch fehlgeschlagen: " + isolationError); }
                try { FCVitoInstallPanelAndEmergencyPatches(fcVitoWheelHarmony); }
                catch (Exception emError)
                { Debug.LogWarning("[FC VITO EM] Hook nicht installiert: " + emError); }
                fcVitoWheelHarmony.Patch(awake, prefix: new HarmonyMethod(prefix));
                // Einmalige Sichtbarkeitsdiagnose nach der nativen Fahrzeuginitialisierung.
                // Kein Eingriff in Materialien, Renderer, LODs oder Original-NEF.
                MethodInfo? carSpawn = AccessTools.Method("com.crenetic.N2019Plugins.Vehicle.Car:OnNetworkSpawn");
                MethodInfo? diagnose = AccessTools.Method(typeof(ModMenu), nameof(FCVitoCarSpawnDiagnostic));
                if (carSpawn != null && diagnose != null)
                    fcVitoWheelHarmony.Patch(carSpawn, postfix: new HarmonyMethod(diagnose));
                else
                    Debug.LogWarning("[FC VITO VIS] Car.OnNetworkSpawn-Diagnose konnte nicht installiert werden.");
                Debug.Log("[FC VITO BUILD] BUTTON_TACHO_PERF_20261123_C - keine periodische Cockpit-Neuinitialisierung");
                Debug.Log("[FC VITO] Rad-Initialisierung und Vito-Sichtbarkeitsdiagnose bereit.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[FC VITO] WheelPatch-Installation fehlgeschlagen: " + ex);
            }
        }

        private void FCVitoUnpatchWheelPatch()
        {
            try { fcVitoWheelHarmony?.UnpatchSelf(); } catch { }
            fcVitoWheelHarmony = null;
            if (fcVitoDiagnosticOwner == this) fcVitoDiagnosticOwner = null;
        }

        // Die Originalmethode laeuft danach unveraendert weiter.
        // __instance ist object, damit diese Datei keine zusaetzliche
        // Compile-Referenz auf das Vehicle-Assembly benoetigt.
        private static void FCVitoWheelAwakePrefix(object __instance)
        {
            try
            {
                Component? connection = __instance as Component;
                if (connection == null) return;
                Transform visual = connection.transform;
                Transform root = visual.root;
                if (root == null || !root.name.StartsWith("POL_VITO_FC", StringComparison.OrdinalIgnoreCase))
                    return;

                string? colliderName = null;
                switch (visual.name)
                {
                    case "Wheel_VL": colliderName = "Wheel_LF"; break;
                    case "Wheel_VR": colliderName = "Wheel_RF"; break;
                    case "Wheel_HL": colliderName = "Wheel_LB"; break;
                    case "Wheel_HR": colliderName = "Wheel_RB"; break;
                }
                if (colliderName == null) return;

                // Vor dem originalen WheelConnection.Awake: visual[] auf die
                // LOD-Meshes der eigenen Radgruppe legen, nicht auf die Gruppe.
                // Die Meshes haben bereits ihren lokalen Karosserie-Offset.
                FieldInfo visualsField = AccessTools.Field(connection.GetType(), "visual");
                if (visualsField != null)
                {
                    var lodMeshes = new List<Transform>();
                    foreach (Transform child in visual)
                        if (child.name.IndexOf("LOD", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            child.GetComponent<MeshFilter>() != null)
                            lodMeshes.Add(child);
                    if (lodMeshes.Count > 0)
                        visualsField.SetValue(connection, lodMeshes.ToArray());
                }

                // Das private Feld kann in einer Basisklasse deklariert sein.
                FieldInfo? field = null;
                for (Type? t = connection.GetType(); t != null && field == null; t = t.BaseType)
                    field = t.GetField("wheel", BindingFlags.Instance | BindingFlags.NonPublic |
                        BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (field == null)
                {
                    Debug.LogError("[FC VITO] Runtime-WheelConnection besitzt kein Feld 'wheel': " + connection.GetType().AssemblyQualifiedName);
                    return;
                }
                // Skidmarker ist ein eigenstaendiges, im Export dauerhaft
                // eingeschaltetes TrailRenderer-Objekt. Immer vor Awake binden.
                FieldInfo skidField = AccessTools.Field(connection.GetType(), "skidmarkRenderer");
                TrailRenderer trail = visual.Find("Skidmarker")?.GetComponent<TrailRenderer>();
                if (trail != null)
                {
                    trail.emitting = false;
                    trail.Clear();
                    if (skidField != null) skidField.SetValue(connection, trail);
                }
                // Bereits korrekt verknuepfte Referenzen niemals ueberschreiben.
                if (field.GetValue(connection) != null) return;

                // WheelCollider liegt in UnityEngine.VehiclesModule. Hier keine
                // statische Typreferenz verwenden, damit das bestehende csproj
                // ohne zusaetzlichen Assembly-Verweis kompiliert.
                Type colliderType = field.FieldType;
                Transform? wheel = root.Find("Wheels/" + colliderName);
                Component? collider = wheel == null ? null : wheel.GetComponent(colliderType);
                if (collider == null)
                {
                    Debug.LogError("[FC VITO] Physikalisches Rad fehlt: Wheels/" + colliderName);
                    return;
                }
                field.SetValue(connection, collider);
                if (fcVitoWheelLogCount++ < 12)
                    Debug.Log("[FC VITO] " + visual.name + " -> " + colliderName + " vor Awake verbunden.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[FC VITO] Radbindung vor Awake fehlgeschlagen: " + ex);
            }
        }
        // Diagnose nur fuer POL_VITO_FC. Die Daten werden unmittelbar beim
        // Spawn und noch einmal nach einem kurzen Initialisierungsintervall
        // erfasst. Es wird NICHTS am Fahrzeug veraendert.
        private static ModMenu? fcVitoDiagnosticOwner;
        private static int fcVitoDiagnosticCount;

        private static void FCVitoCarSpawnDiagnostic(object __instance)
        {
            try
            {
                Component car = __instance as Component;
                if (car == null || car.gameObject == null) return;
                if (!car.gameObject.name.StartsWith("POL_VITO_FC", StringComparison.OrdinalIgnoreCase)) return;
                FCVitoLogVisualState(car.gameObject, "OnNetworkSpawn");
                FCVitoLogSeats(car);
                FCVitoInspectNative(car.gameObject, GameDatabase.Instance == null ? null : GameDatabase.Instance.FindObject("NEF"), "SPAWN");
                if (fcVitoDiagnosticOwner != null && fcVitoDiagnosticCount++ < 8)
                    fcVitoDiagnosticOwner.StartCoroutine(fcVitoDiagnosticOwner.FCVitoDelayedVisualDiagnostic(car.gameObject));
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO VIS] Spawn-Diagnose fehlgeschlagen: " + ex); }
        }

        private static void FCVitoLogSeats(Component car)
        {
            try
            {
                Type seatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Seat");
                Type carSeatType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarSeat");
                Component[] seats = seatType == null ? new Component[0] :
                    car.gameObject.GetComponentsInChildren(seatType, true);
                object driverSeat = AccessTools.Field(car.GetType(), "DriverSeat")?.GetValue(car) ??
                    AccessTools.Property(car.GetType(), "DriverSeat")?.GetValue(car, null);
                Debug.Log("[FC VITO SEATS] Runtime | seats=" + seats.Length +
                    " driverSeat=" + (driverSeat == null ? "NULL" : driverSeat.ToString()));
                foreach (Component s in seats)
                {
                    object isDriver = carSeatType != null && carSeatType.IsInstanceOfType(s) ?
                        AccessTools.Field(carSeatType, "isDriver")?.GetValue(s) : null;
                    Debug.Log("[FC VITO SEATS] " + FCVitoRelativePath(car.transform, s.transform) +
                        " | active=" + s.gameObject.activeInHierarchy +
                        " layer=" + s.gameObject.layer + " isDriver=" + isDriver +
                        " colliders=" + s.GetComponents<Collider>().Length);
                }
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO SEATS] Diagnose: " + ex.Message); }
        }

        private IEnumerator FCVitoDelayedVisualDiagnostic(GameObject spawned)
        {
            yield return new WaitForSecondsRealtime(2f);
            if (spawned != null)
            {
                FCVitoLogVisualState(spawned, "2s nach Spawn");
                FCVitoInspectNative(spawned, GameDatabase.Instance == null ? null : GameDatabase.Instance.FindObject("NEF"), "2S");
                FCVitoInspectNearbyVehicles(spawned);
                FCVitoInspectGateRuntime(spawned);
                FCVitoLogDriveAndInteractionRuntime(spawned);
                FCVitoLogFinishingRuntime(spawned);
                FCVitoCheckTachoNeedles(spawned);
                FCVitoLogPanelRuntime(spawned);
            }
        }

        private static void FCVitoCheckTachoNeedles(GameObject vito)
        {
            Type pointerType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.UI.TachoPointer");
            Type tachoType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.UI.Tacho");
            if (pointerType == null || tachoType == null) return;
            Component gauge = vito.transform.Find("Tacho/Background")?.GetComponent(tachoType);
            Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
            Component car = carType == null ? null : vito.GetComponent(carType);
            object speed = car == null ? null : AccessTools.Property(car.GetType(), "Speed")?.GetValue(car, null);
            object onboard = car == null ? null : AccessTools.Property(car.GetType(), "IsLocalPlayerOnboard")?.GetValue(car, null);
            foreach (string name in new[] { "PointerSpeed", "PointerRPM" })
            {
                Component pointer = vito.transform.Find("Tacho/Background/" + name)?.GetComponent(pointerType);
                if (pointer == null) continue;
                float min = Convert.ToSingle(FCVitoFindPrivateField(pointerType, "MinValue")?.GetValue(pointer) ?? 0f);
                float max = Convert.ToSingle(FCVitoFindPrivateField(pointerType, "MaxValue")?.GetValue(pointer) ?? 0f);
                FieldInfo factor = FCVitoFindPrivateField(pointerType, "factor");
                float existingFactor = Convert.ToSingle(factor?.GetValue(pointer) ?? 0f);
                if (factor != null && max > min && ((float.IsNaN(existingFactor) || float.IsInfinity(existingFactor)) || existingFactor <= 0f))
                    factor.SetValue(pointer, 1f / (max - min));
                Debug.Log("[FC VITO TACHO RUNTIME] " + name + " min=" + min + " max=" + max +
                    " factor=" + factor?.GetValue(pointer) + " gauge=" + (gauge != null) +
                    " speed=" + speed + " onboard=" + onboard);
            }
        }

        // Ausgaben nur einmal 2 Sekunden nach Spawn, keine Update-Schleife.
        private static void FCVitoLogPanelRuntime(GameObject vito)
        {
            try
            {
                Type p = AccessTools.TypeByName("LocalPanel.CarPanelController");
                Type element = AccessTools.TypeByName("LocalPanel.PanelElement");
                Type filter = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.SeatFilter");
                Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                Component panel = p == null ? null : vito.GetComponent(p);
                Array panelArray = panel == null ? null : FCVitoFindPrivateField(p, "panels")?.GetValue(panel) as Array;
                int count = element == null ? 0 : vito.GetComponentsInChildren(element, true).Length;
                Debug.Log("[FC VITO BUTTONS RUNTIME] Controller=" + (panel != null) +
                    " panels=" + (panelArray == null ? -1 : panelArray.Length) +
                    " elements=" + count);
                if (filter != null)
                    foreach (Component sf in vito.GetComponentsInChildren(filter, true))
                    {
                        Component linked = FCVitoFindPrivateField(filter, "seat")?.GetValue(sf) as Component;
                        Debug.Log("[FC VITO BUTTONS RUNTIME] Filter " +
                            FCVitoRelativePath(vito.transform, sf.transform) +
                            " seat=" + (linked == null ? "NULL" : FCVitoRelativePath(vito.transform, linked.transform)));
                    }
                Component car = carType == null ? null : vito.GetComponent(carType);
                object info = car == null ? null : AccessTools.Property(carType, "Info")?.GetValue(car, null);
                Debug.Log("[FC VITO EM RUNTIME] Info=" + (info != null) +
                    " HasEmMode=" + (car == null ? "?" : AccessTools.Property(carType, "HasEmMode")?.GetValue(car, null)) +
                    " EMState=" + (car == null ? "?" : AccessTools.Property(carType, "EMState")?.GetValue(car, null)));
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO BUTTONS RUNTIME] " + ex.Message); }
        }

        private static void FCVitoLogFinishingRuntime(GameObject vito)
        {
            foreach (string path in new[] { "Tacho", "Navi" })
            {
                Transform node = vito.transform.Find(path);
                Component canvas = node == null ? null : node.GetComponent("Canvas");
                Debug.Log("[FC VITO UI RUNTIME] " + path + " node=" + (node != null) +
                    " active=" + (node == null ? "?" : node.gameObject.activeInHierarchy.ToString()) +
                    " canvasEnabled=" + (canvas is Behaviour b ? b.enabled.ToString() : "NULL") +
                    " layer=" + (node == null ? "?" : node.gameObject.layer.ToString()));
            }
            Type tachoType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.UI.Tacho");
            Component tacho = tachoType == null ? null :
                vito.transform.Find("Tacho/Background")?.GetComponent(tachoType);
            object target = tacho == null ? null : FCVitoFindPrivateField(tachoType, "target")?.GetValue(tacho);
            Debug.Log("[FC VITO UI RUNTIME] Tacho targetIsVito=" +
                (target is Component c && c.transform.root == vito.transform));
            Type dynamicType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarDynamicLight");
            FieldInfo sources = dynamicType == null ? null : FCVitoFindPrivateField(dynamicType, "sourceLights");
            if (dynamicType != null)
                foreach (Component dynamic in vito.GetComponentsInChildren(dynamicType, true))
                {
                    Array sourceArray = sources?.GetValue(dynamic) as Array;
                    Component light = dynamic.GetComponent("Light");
                    PropertyInfo intensity = light?.GetType().GetProperty("intensity");
                    Debug.Log("[FC VITO BLUE GLOW RUNTIME] " +
                        FCVitoRelativePath(vito.transform, dynamic.transform) +
                        " sourceLights=" + (sourceArray == null ? -1 : sourceArray.Length) +
                        " intensity=" + (intensity?.GetValue(light, null) ?? "?") +
                        " enabled=" + (light is Behaviour b && b.enabled));
                }
        }

        // Gezielt und einmalig nach Spawn protokollieren, ob die nativen
        // Fahr- und Tuerkomponenten die Exportreferenzen uebernommen haben.
        private static void FCVitoLogDriveAndInteractionRuntime(GameObject vito)
        {
            try
            {
                Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                Component car = carType == null ? null : vito.GetComponent(carType);
                foreach (string name in new[] { "brakeLight", "reverseLight", "centerOfMass" })
                {
                    FieldInfo f = carType == null ? null : AccessTools.Field(carType, name);
                    Component target = car == null ? null : f?.GetValue(car) as Component;
                    Debug.Log("[FC VITO DRIVE] Car." + name + " => " +
                        (target == null ? "NULL" : FCVitoRelativePath(vito.transform, target.transform)) +
                        " enabled=" + (target is Behaviour b ? b.enabled.ToString() : "?"));
                }
                Type aiType = AccessTools.TypeByName("AIDriver");
                Component driver = aiType == null ? null : vito.GetComponent(aiType);
                PropertyInfo info = aiType == null ? null : AccessTools.Property(aiType, "Info");
                Debug.Log("[FC VITO DRIVE] AIController=" + (driver != null) +
                    " enabled=" + (driver is Behaviour enabledAI && enabledAI.enabled) +
                    " AICarInfo=" + (driver != null && info?.GetValue(driver, null) != null) +
                    " layer=" + vito.layer + " FahrzeugCollider=" +
                    (vito.GetComponent<BoxCollider>()?.enabled.ToString() ?? "NULL"));
                foreach (string wheel in new[] { "Wheel_VL", "Wheel_VR", "Wheel_HL", "Wheel_HR" })
                {
                    TrailRenderer tr = vito.transform.Find("Visuals/" + wheel + "/Skidmarker")?
                        .GetComponent<TrailRenderer>();
                    if (tr != null) Debug.Log("[FC VITO DRIVE] " + wheel +
                        " skidEmitting=" + tr.emitting + " trailPosition=" + tr.transform.position);
                }
                Type toggleType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.InteractionColliderToggle");
                if (toggleType != null)
                {
                    foreach (string path in new[] { "Seats/Driver/Driver_Seat",
                        "Seats/Passenger_Front/Passenger_Seat" })
                    {
                        Component toggle = vito.transform.Find(path)?.GetComponent(toggleType);
                        FieldInfo open = AccessTools.Field(toggleType, "openCollider");
                        FieldInfo close = AccessTools.Field(toggleType, "closeCollider");
                        Collider[] opened = toggle == null ? null : open?.GetValue(toggle) as Collider[];
                        Collider[] closed = toggle == null ? null : close?.GetValue(toggle) as Collider[];
                        Debug.Log("[FC VITO DRIVE] " + path + " openColliders=" +
                            (opened == null ? -1 : opened.Length) + " closeColliders=" +
                            (closed == null ? -1 : closed.Length));
                    }
                }
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO DRIVE] Diagnose: " + ex.Message); }
        }

        // Nur Diagnose: bestaetigt, ob POL/NEF/zweiter Vito eigenstaendig
        // am gleichen Stellplatz steht. NIEMALS fremde Fahrzeuge despawnen.
        private static void FCVitoInspectGateRuntime(GameObject vito)
        {
            Type gateType = AccessTools.TypeByName("com.crenetic.N2019Plugins.GameUnits.Gate");
            if (gateType == null) return;
            FieldInfo content = AccessTools.Field(gateType, "content");
            foreach (string path in new[] { "Seats/Driver", "Seats/Passenger_Front", "Visuals/Backdoor", "Visuals/SlideDoor_L", "Visuals/SlideDoor_R" })
            {
                Transform node = vito.transform.Find(path);
                Component gate = node == null ? null : node.GetComponent(gateType);
                if (gate == null) continue;
                GameObject seat = content == null ? null : content.GetValue(gate) as GameObject;
                PropertyInfo isInteractive = AccessTools.Property(gate.GetType(), "IsInteractive");
                PropertyInfo isOpen = AccessTools.Property(gate.GetType(), "IsOpen");
                Debug.Log("[FC VITO GATE RUNTIME] " + path +
                    " interactive=" + (isInteractive == null ? "?" : isInteractive.GetValue(gate, null)?.ToString()) +
                    " open=" + (isOpen == null ? "?" : isOpen.GetValue(gate, null)?.ToString()) +
                    " gateCollider=" + (node.GetComponent<Collider>()?.enabled.ToString() ?? "NONE") +
                    " content=" + (seat == null ? "NULL" : seat.name + " active=" + seat.activeInHierarchy));
            }
        }

        private static void FCVitoInspectNearbyVehicles(GameObject vito)
        {
            if (vito == null) return;
            try
            {
                Type carType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.Car");
                if (carType == null) return;
                int nearby = 0;
                foreach (UnityEngine.Object item in Resources.FindObjectsOfTypeAll(carType))
                {
                    Component other = item as Component;
                    if (other == null || other.gameObject == null || other.gameObject == vito) continue;
                    if (!other.gameObject.scene.IsValid() || !other.gameObject.activeInHierarchy) continue;
                    float distance = Vector3.Distance(vito.transform.position, other.transform.position);
                    if (distance > 12f) continue;
                    nearby++;
                    Debug.LogWarning("[FC VITO OVERLAP] Eigenstaendiges Fahrzeug in " +
                        distance.ToString("F2") + " m Entfernung: " + other.gameObject.name +
                        " instance=" + other.gameObject.GetInstanceID() +
                        " position=" + other.transform.position);
                }
                Debug.Log("[FC VITO OVERLAP] Echte separate Car-Instanzen im 12-m-Umkreis=" + nearby +
                    "; Vito=" + vito.GetInstanceID() + " position=" + vito.transform.position);
            }
            catch (Exception ex) { Debug.LogWarning("[FC VITO OVERLAP] Diagnose fehlgeschlagen: " + ex.Message); }
        }

        private static void FCVitoLogVisualState(GameObject car, string phase)
        {
            Transform visuals = car.transform.Find("Visuals");
            Transform body = car.transform.Find("Visuals/Main_body/Body_LOD0");
            Renderer[] renderers = car.GetComponentsInChildren<Renderer>(true);
            int active = 0, enabled = 0, visible = 0;
            foreach (Renderer renderer in renderers)
            {
                if (renderer.gameObject.activeInHierarchy) active++;
                if (renderer.enabled) enabled++;
                if (renderer.isVisible) visible++;
            }
            Debug.Log("[FC VITO VIS] " + phase + " | car=" + car.name +
                " active=" + car.activeInHierarchy + " layer=" + car.layer +
                " visuals=" + (visuals == null ? "FEHLT" : visuals.gameObject.activeInHierarchy.ToString()) +
                " body=" + (body == null ? "FEHLT" : body.gameObject.activeInHierarchy.ToString()) +
                " rendererGesamt=" + renderers.Length + " active=" + active +
                " enabled=" + enabled + " isVisible=" + visible);
            if (body == null) return;
            Renderer bodyRenderer = body.GetComponent<Renderer>();
            MeshFilter filter = body.GetComponent<MeshFilter>();
            if (bodyRenderer == null)
            {
                Debug.LogWarning("[FC VITO VIS] Body_LOD0 hat keinen Renderer.");
                return;
            }
            string materials = "";
            foreach (Material mat in bodyRenderer.sharedMaterials)
            {
                if (materials.Length > 0) materials += " | ";
                materials += mat == null ? "NULL" : mat.name + " [" +
                    (mat.shader == null ? "Shader NULL" : mat.shader.name) + "]";
            }
            Debug.Log("[FC VITO VIS] Body_LOD0 | active=" + bodyRenderer.gameObject.activeInHierarchy +
                " enabled=" + bodyRenderer.enabled + " forceOff=" + bodyRenderer.forceRenderingOff +
                " isVisible=" + bodyRenderer.isVisible + " mesh=" +
                (filter == null || filter.sharedMesh == null ? "NULL" : filter.sharedMesh.name) +
                " materials=" + materials + " worldPos=" + body.position);
            LODGroup[] lodGroups = car.GetComponentsInChildren<LODGroup>(true);
            foreach (LODGroup lod in lodGroups)
                Debug.Log("[FC VITO VIS] LODGroup " + lod.name + " enabled=" + lod.enabled +
                    " active=" + lod.gameObject.activeInHierarchy + " lods=" + lod.GetLODs().Length);
        }

        private Harmony? fcVitoGpsHarmony;
        private static int fcVitoGpsLogCount;

        private void FCVitoInstallGpsPatch()
        {
            if (fcVitoGpsHarmony != null) return;
            try
            {
                Type? gpsType = AccessTools.TypeByName("com.crenetic.Notruf2019.UI.GPS");
                MethodInfo? onEnable = gpsType == null ? null : AccessTools.Method(gpsType, "OnEnable");
                MethodInfo? prefix = AccessTools.Method(typeof(ModMenu), nameof(FCVitoGpsOnEnablePrefix));
                if (onEnable == null || prefix == null)
                {
                    Debug.LogError("[FC VITO GPS] GPS.OnEnable oder Prefix nicht gefunden. Kein Patch installiert.");
                    return;
                }

                fcVitoGpsHarmony = new Harmony("de.notruf112.firecontrol.vito.gps");
                fcVitoGpsHarmony.Patch(onEnable, prefix: new HarmonyMethod(prefix));
                Debug.Log("[FC VITO GPS] GPS.MapView-Reparatur fuer POL_VITO_FC installiert.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[FC VITO GPS] Patchinstallation fehlgeschlagen: " + ex);
                try { fcVitoGpsHarmony?.UnpatchSelf(); } catch { }
                fcVitoGpsHarmony = null;
            }
        }

        private void FCVitoUnpatchGpsPatch()
        {
            try { fcVitoGpsHarmony?.UnpatchSelf(); } catch { }
            fcVitoGpsHarmony = null;
        }

        // Nur ein Prefix: die originale GPS.OnEnable-Methode wird NICHT uebersprungen.
        private static void FCVitoGpsOnEnablePrefix(object __instance)
        {
            try
            {
                Component? gps = __instance as Component;
                if (gps == null) return;

                Transform root = gps.transform.root;
                if (root == null ||
                    !root.name.StartsWith("POL_VITO_FC", StringComparison.OrdinalIgnoreCase))
                    return;

                FieldInfo? mapField = null;
                for (Type? type = gps.GetType(); type != null && mapField == null; type = type.BaseType)
                    mapField = type.GetField("MapView", BindingFlags.Instance |
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

                if (mapField == null)
                {
                    Debug.LogError("[FC VITO GPS] GPS.MapView-Feld in " + gps.GetType().FullName + " nicht gefunden.");
                    return;
                }

                // Bereits korrekt gesetzte GPS-Verbindungen bleiben unberuehrt.
                if (mapField.GetValue(gps) is UnityEngine.Object existing && existing != null)
                    return;

                // Das im Nutzer-Prefab existierende Navi/RawImage wird direkt verwendet.
                Transform? imageNode = gps.transform.Find("RawImage");
                if (imageNode == null)
                    imageNode = root.Find("Navi/RawImage");
                if (imageNode == null)
                {
                    Debug.LogError("[FC VITO GPS] RawImage-Objekt fehlt: POL_VITO_FC/Navi/RawImage.");
                    return;
                }

                // FieldType ist UnityEngine.UI.RawImage. Keine neue UI-Assembly-
                // Referenz im FireControl-Projekt erforderlich.
                Component? rawImage = imageNode.GetComponent(mapField.FieldType);
                if (rawImage == null)
                {
                    Debug.LogError("[FC VITO GPS] RawImage-Komponente fehlt auf " + imageNode.name + ".");
                    return;
                }

                mapField.SetValue(gps, rawImage);
                if (fcVitoGpsLogCount++ < 8)
                    Debug.Log("[FC VITO GPS] MapView vor GPS.OnEnable zugewiesen: " + imageNode.name);
            }
            catch (Exception ex)
            {
                Debug.LogError("[FC VITO GPS] MapView-Zuweisung fehlgeschlagen: " + ex);
            }
        }
    }
}
