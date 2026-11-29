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

        private string fcDoorLightDiagnosisStatus = "Noch keine POL_FC-Lichtdiagnose";
        private static void FCDiagGroup(StringBuilder report, string label, Transform root, string group)
        {
            report.AppendLine("=== " + label + " / " + group + " ===");
            if (root == null) { report.AppendLine("ROOT FEHLT"); return; }
            Transform visuals = root.Find("Visuals");
            if (visuals == null) { report.AppendLine("VISUALS FEHLT"); return; }
            var nodes = FCFindLightGroups(visuals, group);
                report.AppendLine("Gruppen: " + nodes.Count + " | Suchname getrimmt: [" + group.Trim() + "]");
                if (nodes.Count == 0)
                    report.AppendLine("KEINE GRUPPE GEFUNDEN: Bundle-Version, uebernommene Visuals und Leerzeichen pruefen");
            foreach (Transform node in nodes)
            {
                report.AppendLine("GRUPPE | " + FCNativePath(node, root) +
                    " | activeSelf=" + node.gameObject.activeSelf +
                    " | activeInHierarchy=" + node.gameObject.activeInHierarchy);
                foreach (Renderer r in node.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    MeshFilter mf = r.GetComponent<MeshFilter>();
                    report.AppendLine("RENDERER | " + FCNativePath(r.transform, root) +
                        " | enabled=" + r.enabled +
                        " | activeSelf=" + r.gameObject.activeSelf +
                        " | activeInHierarchy=" + r.gameObject.activeInHierarchy +
                        " | mesh=" + (mf != null && mf.sharedMesh != null ? mf.sharedMesh.name : "KEIN MESH FILTER") +
                        " | materials=" + r.sharedMaterials.Length);
                }
            }
        }

        private void FCDiagnoseDoorLights()
        {
            try
            {
                var report = new StringBuilder();
                report.AppendLine("FIRE CONTROL 3.5.0 - POL_FC TUER-/HECKBLITZER DIAGNOSE");
                report.AppendLine("Zeit: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                report.AppendLine("Szene: " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
                string[] groups = { "L_emergency_F_blue", "L_emergency_F_2_blue", "L_emergency_F_3_blue", "L_emergency_B_2_blue" };
                if (fcVehiclePrefab == null)
                    report.AppendLine("BUNDLE-PREFAB NICHT GELADEN: zuerst POL_FC im Spiel laden");
                else foreach (string group in groups)
                    FCDiagGroup(report, "ASSETBUNDLE POL_FC", fcVehiclePrefab.transform, group);

                Type curveType = AccessTools.TypeByName("com.crenetic.N2019Plugins.Vehicle.CarLightCurve");
                int count = 0;
                foreach (FCRealPoliceFlash entry in fcRealPolice)
                {
                    if (entry.Root == null || entry.Controller == null) continue;
                    count++;
                    report.AppendLine("\n=== LIVE POLIZEIFAHRZEUG " + count + " : " + entry.Root.name + " ===");
                    foreach (string group in groups) FCDiagGroup(report, "LIVE", entry.Root, group);
                    FieldInfo? tableField = FCNativeField(entry.Controller.GetType(), "carLights");
                    FieldInfo? meshesField = curveType == null ? null : FCNativeField(curveType, "lightMeshes");
                    var table = tableField == null ? null : tableField.GetValue(entry.Controller) as System.Collections.IDictionary;
                    if (table == null || meshesField == null)
                    {
                        report.AppendLine("CARLIGHT-API FEHLT: carLights oder lightMeshes nicht lesbar");
                        continue;
                    }
                    foreach (System.Collections.DictionaryEntry pair in table)
                    {
                        if (!(pair.Value is Array array)) continue;
                        foreach (object obj in array)
                        {
                            Component? component = obj as Component;
                            if (component == null) continue;
                            Renderer[]? meshes = meshesField.GetValue(component) as Renderer[];
                            if (meshes == null) continue;
                            foreach (Renderer renderer in meshes)
                            {
                                if (renderer == null) continue;
                                string path = FCNativePath(renderer.transform, entry.Root);
                                if (path.IndexOf("emergency", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    path.IndexOf("frontblitz", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                report.AppendLine("ZUGEORDNET | group=" + pair.Key +
                                    " | curve=" + component.name +
                                    " | renderer=" + path +
                                    " | enabled=" + renderer.enabled +
                                    " | active=" + renderer.gameObject.activeInHierarchy);
                            }
                        }
                    }
                }
                report.AppendLine("LIVE POL_FC ANZAHL: " + count);
                report.AppendLine("HINWEIS: Wenn BUNDLE einen Renderer hat, LIVE aber nicht, liegt das Problem bei FCMergeVisualTree.");
                report.AppendLine("Wenn LIVE den Renderer hat, aber keine ZUGEORDNET-Zeile, liegt das Problem bei FCInstallNativePoliceLights.");
                report.AppendLine("Wenn zugeordnet aber active=false: Elternobjekte und Tueranimation pruefen.");
                string folder = Path.Combine(Paths.ConfigPath, "FireControl");
                Directory.CreateDirectory(folder);
                string file = Path.Combine(folder, "POL_FC_Tuerblitzer_Diagnose.txt");
                ;
                fcDoorLightDiagnosisStatus = "Diagnose gespeichert: " + file + " | Fahrzeuge=" + count;
                ;
            }
            catch (Exception ex)
            {
                fcDoorLightDiagnosisStatus = "Diagnose fehlgeschlagen: " + ex.Message;
                ;
            }
        }

        private void DrawGraphicsTab()
        {
            GUILayout.Label("GRAFIK & REFLEXIONEN", headingStyle);
            GUILayout.Space(16f);

            // Nur noch diese drei Profil-Buttons. Keine alten Slider oder Licht-Diagnosen.
            int active = FCGraphicsOverrideDiagnostics.ActiveProfile;
            bool ready = FCGraphicsOverrideDiagnostics.Ready;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("ORIGINAL", active == 0 ? activeButtonStyle : buttonStyle))
            {
                if (!FCGraphicsOverrideDiagnostics.SelectProfile(0))
                    statusMessage = "Grafikmodul nicht verfuegbar";
                else statusMessage = "Grafikprofil: Original (gespeichert)";
            }
            if (GUILayout.Button("REALISTISCH", active == 1 ? activeButtonStyle : buttonStyle))
            {
                if (!FCGraphicsOverrideDiagnostics.SelectProfile(1))
                    statusMessage = "Grafikmodul nicht verfuegbar";
                else statusMessage = "Grafikprofil: Realistisch (gespeichert)";
            }
            if (GUILayout.Button("CINEMATIC", active == 2 ? activeButtonStyle : buttonStyle))
            {
                if (!FCGraphicsOverrideDiagnostics.SelectProfile(2))
                    statusMessage = "Grafikmodul nicht verfuegbar";
                else statusMessage = "Grafikprofil: Cinematic (gespeichert)";
            }
            GUILayout.EndHorizontal();
            if (!ready)
                GUILayout.Label("Grafikmodul wird noch initialisiert.", infoStyle);
        }
    }
}
