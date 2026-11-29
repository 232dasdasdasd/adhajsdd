#pragma warning disable CS8600, CS8603, CS8604, CS8618, CS8625

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using BepInEx;
using BepInEx.Unity.Mono;
using UnityEngine;
using com.crenetic.Notruf2019.Game;
using com.crenetic.Notruf2019.Situation;
using com.crenetic.N2019Plugins.GameUnits;
using System.Text;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace Notruf112ModMenu
{
    public partial class ModMenu : BaseUnityPlugin
    {
        // Bestehende Einsatzliste bleibt erhalten. Eigene XML-Einsaetze
        // sind ein eigener Abschnitt im selben Tab und werden ohne
        // Originalmissions-Vorlage als LOKALES FireControl-Szenario geladen.

        private void LoadMissions()
        {
            try
            {
                SituationController controller = GetSituationController();
                if (controller == null)
                {
                    statusMessage = "Keine aktive Spielwelt";
                    return;
                }
                MethodInfo method = typeof(SituationController).GetMethod(
                    "GetSituationTemplates",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (method == null)
                {
                    statusMessage = "Einsatzliste nicht gefunden";
                    return;
                }
                missionTemplates = method.Invoke(controller, null) as IList;
                selectedMission = -1;
                statusMessage = missionTemplates == null
                    ? "Einsatzliste konnte nicht geladen werden"
                    : missionTemplates.Count + " Originaleinsaetze geladen";
            }
            catch (Exception ex)
            {
                statusMessage = "Fehler beim Laden der Einsaetze: " + ex.Message;
            }
        }

        private Vector2 missionTabScroll;
        private Vector2 fcMissionSavedListScroll;
        private List<string> fcMissionSavedFiles = new List<string>();
        private readonly Dictionary<string, string> fcMissionSavedLabels = new Dictionary<string, string>();
        private float fcMissionSavedNextRefresh;
        private string fcMissionSelectedSavedFile = "";
        private string fcMissionSearchOwn = "";

        private void FCRefreshSavedMissions(bool force)
        {
            if (!force && Time.unscaledTime < fcMissionSavedNextRefresh) return;
            fcMissionSavedNextRefresh = Time.unscaledTime + 4f;
            fcMissionSavedFiles = FCMissionEditorListSavedProjects();
            // Keine 12k Prefab-Suchen beim Menuewechsel; nur XML-Dateinamen.
            if (force) FCMissionEditorLog("LIST", "Gespeicherte FireControl-Missionen geladen: " + fcMissionSavedFiles.Count);
            fcMissionSavedLabels.Clear();
            foreach (string file in fcMissionSavedFiles)
                fcMissionSavedLabels[file] = FCMissionEditorGetProjectDisplayName(file);
            if (!string.IsNullOrEmpty(fcMissionSelectedSavedFile) &&
                !fcMissionSavedFiles.Contains(fcMissionSelectedSavedFile))
                fcMissionSelectedSavedFile = "";
        }

        private void DrawMissionsTab()
        {
            if (fcMissionEditorPageOpen)
            {
                FCMissionEditorDrawPage();
                return;
            }

            missionTabScroll = GUILayout.BeginScrollView(missionTabScroll);
            GUILayout.Label("EINSATZLEITSTELLE", headingStyle);
            GUILayout.Space(8);
            SituationController controller = GetSituationController();
            GUILayout.Label(controller == null
                ? "Status: Keine aktive Spielwelt"
                : controller.IsSituationActive ? "Status: EINSATZ AKTIV" : "Status: EINSATZBEREIT", textStyle);
            GUILayout.Space(10);

            // Eigene Einsaetze - einzeln laden, auswaehlen und starten.
            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label("EIGENE FIRECONTROL-MISSIONEN", headingStyle);
            GUILayout.Label("Gespeicherte XML-Projekte aus BepInEx/config/FireControl/Missions. " +
                "Eigene Fahrzeugmissionen. Im Editor Fahrzeuge auswaehlen, pro Fahrzeug 3D-Parkziel setzen und speichern.", infoStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("MISSION ERSTELLEN / BEARBEITEN", activeButtonStyle, GUILayout.Width(360f)))
                FCMissionEditorOpenPage();
            if (GUILayout.Button("EIGENE MISSIONEN LADEN / AKTUALISIEREN", buttonStyle))
                FCRefreshSavedMissions(true);
            GUILayout.EndHorizontal();

            FCRefreshSavedMissions(false);
            GUILayout.Label("Eigene gespeicherte Missionen: " + fcMissionSavedFiles.Count, infoStyle);
            fcMissionSearchOwn = GUILayout.TextField(fcMissionSearchOwn, GUILayout.Height(30));
            fcMissionSavedListScroll = GUILayout.BeginScrollView(fcMissionSavedListScroll, GUILayout.Height(165f));
            foreach (string file in fcMissionSavedFiles)
            {
                string label;
                if (!fcMissionSavedLabels.TryGetValue(file, out label)) label = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(fcMissionSearchOwn) &&
                    label.IndexOf(fcMissionSearchOwn, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (GUILayout.Button((file == fcMissionSelectedSavedFile ? "[AUSGEWAEHLT] " : "") + label,
                    file == fcMissionSelectedSavedFile ? activeButtonStyle : smallButtonStyle))
                {
                    fcMissionSelectedSavedFile = file;
                    FCMissionEditorLog("LIST_SELECT", "Eigene Mission: " + label);
                }
            }
            GUILayout.EndScrollView();

            if (!string.IsNullOrEmpty(fcMissionSelectedSavedFile))
            {
                GUILayout.Label("Ausgewaehlt: " + Path.GetFileNameWithoutExtension(fcMissionSelectedSavedFile), infoStyle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("EIGENE MISSION BEARBEITEN", buttonStyle))
                {
                    FCMissionEditorLoad(fcMissionSelectedSavedFile);
                    FCMissionEditorOpenPage();
                }
                if (GUILayout.Button("EIGENE MISSION STARTEN", activeButtonStyle))
                {
                    if (controller == null || !controller.IsServer || controller.IsSituationActive || SituationController.IsBusy)
                    {
                        statusMessage = "Eigene Mission: nur als Host ohne aktive Originalmission starten";
                        FCMissionEditorLog("START_BLOCKED", statusMessage);
                    }
                    else
                    {
                        FCMissionEditorLog("START_REQUEST", "Gespeichertes Szenario: " + fcMissionSelectedSavedFile);
                        FCMissionEditorStartSavedProject(fcMissionSelectedSavedFile);
                    }
                }
                GUILayout.EndHorizontal();
            }
            FCMissionEditorDrawSavedMissionStatus();
            GUILayout.EndVertical();
            GUILayout.Space(15);

            // Unveraenderte Originaleinsatz-Verwaltung.
            GUILayout.Label("ORIGINALE EINSÄTZE", headingStyle);
            GUILayout.Space(10);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("EINSÄTZE LADEN / AKTUALISIEREN", activeButtonStyle, GUILayout.Width(340f)))
            {
                LoadMissions();
                FCRefreshSavedMissions(true);
            }
            GUILayout.FlexibleSpace();
            GUILayout.Label(missionTemplates == null ? "Nicht geladen" : missionTemplates.Count + " Vorlagen", textStyle);
            GUILayout.EndHorizontal();
            GUILayout.Space(10);
            GUILayout.Label("EINSATZ SUCHEN", textStyle);
            searchText = GUILayout.TextField(searchText, GUILayout.Height(32));
            GUILayout.Space(10);
            missionScroll = GUILayout.BeginScrollView(missionScroll, GUILayout.Height(270));
            if (missionTemplates != null)
            {
                for (int i = 0; i < missionTemplates.Count; i++)
                {
                    SituationController.SituationTemplate mission = missionTemplates[i] as SituationController.SituationTemplate;
                    if (mission == null) continue;
                    string label = mission.name + "  |  " + mission.place + "  |  Variante " + mission.variation;
                    if (!string.IsNullOrEmpty(searchText) && label.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    GUIStyle style = selectedMission == i ? activeButtonStyle : listStyle;
                    if (GUILayout.Button(label, style))
                    {
                        selectedMission = i;
                        confirmReset = false;
                    }
                }
            }
            else GUILayout.Label("Klicke auf EINSÄTZE LADEN, um die Originaleinsaetze anzuzeigen.", textStyle);
            GUILayout.EndScrollView();
            GUILayout.Space(10);
            if (missionTemplates != null && selectedMission >= 0 && selectedMission < missionTemplates.Count)
            {
                SituationController.SituationTemplate mission = missionTemplates[selectedMission] as SituationController.SituationTemplate;
                if (mission != null)
                {
                    GUILayout.Label("AUSGEWÄHLT: " + mission.name, headingStyle);
                    GUILayout.Label("Ort: " + mission.place + "   |   Variante: " + mission.variation, textStyle);
                }
            }
            GUILayout.Space(10);
            if (GUILayout.Button("AUSGEWÄHLTEN EINSATZ STARTEN", activeButtonStyle)) StartSelectedMission();
            GUILayout.Space(5);
            if (!confirmReset)
            {
                if (GUILayout.Button("ALLE AKTIVEN EINSÄTZE BEENDEN / ZURÜCKSETZEN", buttonStyle)) confirmReset = true;
            }
            else
            {
                GUILayout.Label("Achtung: Alle laufenden Einsätze werden entfernt!", textStyle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("JA, ALLE ZURÜCKSETZEN", activeButtonStyle))
                {
                    ResetAllMissions();
                    confirmReset = false;
                }
                if (GUILayout.Button("ABBRECHEN", buttonStyle)) confirmReset = false;
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
        }

        private void StartSelectedMission()
        {
            try
            {
                SituationController controller = GetSituationController();
                if (controller == null || !controller.IsServer || SituationController.IsBusy || controller.IsSituationActive)
                {
                    statusMessage = "Start nicht möglich: Einsatz aktiv oder keine Serverberechtigung";
                    return;
                }
                if (missionTemplates == null || selectedMission < 0 || selectedMission >= missionTemplates.Count)
                {
                    statusMessage = "Bitte einen Einsatz auswählen";
                    return;
                }
                SituationController.SituationTemplate mission = missionTemplates[selectedMission] as SituationController.SituationTemplate;
                if (mission == null) return;
                controller.ReplayServerRpc(mission.name, string.Empty, mission.place, mission.variation);
                statusMessage = "Einsatzstart angefordert: " + mission.name;
            }
            catch (Exception ex)
            {
                statusMessage = "Fehler beim Einsatzstart: " + ex.Message;
            }
        }

        private void ResetAllMissions()
        {
            try
            {
                SituationController controller = GetSituationController();
                if (controller == null || !controller.IsServer)
                {
                    statusMessage = "Zurücksetzen nur auf dem Server möglich";
                    return;
                }
                if (SituationController.IsBusy)
                {
                    statusMessage = "Bitte warten: Einsatz wird vorbereitet";
                    return;
                }
                controller.ResetToStart();
                statusMessage = "Alle Einsätze zurückgesetzt";
            }
            catch (Exception ex)
            {
                statusMessage = "Fehler beim Zurücksetzen: " + ex.Message;
            }
        }
    }
}
