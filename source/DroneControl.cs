// DroneControl - Nuclear Option BepInEx plugin
// Take direct control of drones launched from your C-75 (or any carrier aircraft),
// cycle between them, and hand them back to the AI while your carrier flies itself.
//
// Written in C# 5 so it can be built with the C# compiler that ships with Windows
// (see build.bat). Host / single-player only: drones are server-owned AI aircraft.

using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using NOPlayer = NuclearOption.Networking.Player;

namespace DroneControl
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class DroneControlPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.dronecontrol.nuclearoption";
        public const string PluginName = "Drone Control";
        public const string PluginVersion = "1.0.8";

        internal static DroneControlPlugin Instance;
        internal static ManualLogSource Log;

        // ---------- config ----------
        internal ConfigEntry<KeyboardShortcut> SwitchKey;
        internal ConfigEntry<KeyboardShortcut> NextKey;
        internal ConfigEntry<KeyboardShortcut> PrevKey;
        internal ConfigEntry<bool> IncludeOtherLaunchers;
        internal ConfigEntry<float> OrbitRadius;
        internal ConfigEntry<float> MinHoldAltitudeAGL;
        internal ConfigEntry<float> OrbitBank;
        internal ConfigEntry<bool> CarrierEvades;
        internal ConfigEntry<bool> ShowOverlay;

        // ---------- drone registry ----------
        private class PendingLaunch
        {
            public Unit Launcher;
            public GameObject Prefab;
            public float Time;
        }

        private class DroneRecord
        {
            public Aircraft Drone;
            public Unit Launcher;
        }

        private static readonly List<PendingLaunch> pending = new List<PendingLaunch>();
        private static readonly List<DroneRecord> drones = new List<DroneRecord>();

        // ---------- control session ----------
        private Aircraft mothership;          // the aircraft you were flying (your C-75)
        private Aircraft controlledDrone;     // drone you are flying right now (null = flying mothership)
        private Aircraft lastDrone;           // remembered so the switch key goes back to it
        private bool inDrone;                 // true while a drone session is active (survives the drone being destroyed)
        private bool weAssignedAuthority;
        private DroneOpsHoldState holdState;

        // ---------- overlay ----------
        private string toastText;
        private float toastUntil;
        private GUIStyle toastStyle;
        private GUIStyle statusStyle;

        // ---------- reflection ----------
        private static MethodInfo playerAircraftSetter;
        private static FieldInfo statusDisplayField;
        private static FieldInfo glocField;
        private static FieldInfo simulatedThrottleField;
        private static FieldInfo collectiveField;
        private static FieldInfo mountedFiredField;
        private static MethodInfo setStartingAiStateMethod;

        private Harmony harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            SwitchKey = Config.Bind("Hotkeys", "Switch drone / carrier", new KeyboardShortcut(KeyCode.Backslash, new KeyCode[0]),
                "Take control of a drone launched by your aircraft. Press again to hand the drone back to the AI and return to your carrier.");
            NextKey = Config.Bind("Hotkeys", "Next drone", new KeyboardShortcut(KeyCode.F9, new KeyCode[0]),
                "While controlling a drone: hand it to the AI and jump to the next drone.");
            PrevKey = Config.Bind("Hotkeys", "Previous drone", new KeyboardShortcut(KeyCode.F7, new KeyCode[0]),
                "While controlling a drone: hand it to the AI and jump to the previous drone.");
            IncludeOtherLaunchers = Config.Bind("Drones", "Include drones from other friendly aircraft", false,
                "If true, you can also take control of drones launched by friendly AI aircraft, not just your own.");
            OrbitRadius = Config.Bind("Carrier autopilot", "Orbit radius (m)", 3000f,
                "While you fly a drone your carrier circles the point where you swapped. This is the smallest circle it will fly; it widens automatically if needed so it never turns too tight.");
            MinHoldAltitudeAGL = Config.Bind("Carrier autopilot", "Minimum altitude above ground (m)", 300f,
                "If you leave the carrier lower than this, its autopilot climbs to this height above the ground first.");
            OrbitBank = Config.Bind("Carrier autopilot", "Orbit bank angle (deg)", 25f,
                "How steeply the carrier banks while circling (10-45). Lower = wider, gentler circle. The circle is always made big enough for this bank at the carrier's speed.");
            CarrierEvades = Config.Bind("Carrier autopilot", "Evade missiles", true,
                "While you fly a drone, the carrier notches incoming missiles (turns side-on to them) and fires flares / chaff, then returns to its orbit.");
            ShowOverlay = Config.Bind("Display", "Show on-screen status", true,
                "Show a small status line and messages while using drone control.");

            BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            PropertyInfo aircraftProp = typeof(NOPlayer).GetProperty("Aircraft", inst);
            if (aircraftProp != null) playerAircraftSetter = aircraftProp.GetSetMethod(true);
            statusDisplayField = typeof(Aircraft).GetField("statusDisplay", inst);
            glocField = typeof(PilotPlayerState).GetField("gloc", inst);
            simulatedThrottleField = typeof(PilotPlayerState).GetField("simulatedThrottle", inst);
            collectiveField = typeof(PilotPlayerState).GetField("collective", inst);
            mountedFiredField = typeof(MountedUnit).GetField("fired", inst);
            setStartingAiStateMethod = typeof(Pilot).GetMethod("SetStartingAiState", inst);

            if (playerAircraftSetter == null)
                Log.LogError("Could not find Player.Aircraft setter - the game may have updated. Drone control is disabled.");

            harmony = new Harmony(PluginGuid);
            try
            {
                MethodInfo fire = typeof(MountedUnit).GetMethod("Fire", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
                MethodInfo firePrefix = typeof(DroneControlPlugin).GetMethod("MountedUnitFirePrefix", BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(fire, new HarmonyMethod(firePrefix), null, null, null, null);

                MethodInfo spawn = typeof(Spawner).GetMethod("SpawnAircraft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
                MethodInfo spawnPostfix = typeof(DroneControlPlugin).GetMethod("SpawnAircraftPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(spawn, null, new HarmonyMethod(spawnPostfix), null, null, null);
            }
            catch (Exception e)
            {
                Log.LogError("Failed to patch the game: " + e);
            }

            Log.LogInfo(PluginName + " " + PluginVersion + " loaded. Switch=" + SwitchKey.Value + " Next=" + NextKey.Value + " Prev=" + PrevKey.Value);
        }

        private void OnDestroy()
        {
            if (harmony != null) harmony.UnpatchSelf();
        }

        // =====================================================================
        // Harmony patches: remember which aircraft launched which drone
        // =====================================================================

        private static void MountedUnitFirePrefix(MountedUnit __instance, Unit owner)
        {
            try
            {
                if (__instance == null || owner == null) return;
                if (mountedFiredField != null && (bool)mountedFiredField.GetValue(__instance)) return; // already launched
                UnitDefinition def = __instance.definition;
                if (def == null || !(def is AircraftDefinition) || def.unitPrefab == null) return;

                PendingLaunch p = new PendingLaunch();
                p.Launcher = owner;
                p.Prefab = def.unitPrefab;
                p.Time = Time.time;
                pending.Add(p);
            }
            catch (Exception e)
            {
                Log.LogWarning("FirePrefix: " + e.Message);
            }
        }

        private static void SpawnAircraftPostfix(GameObject prefab, Aircraft __result)
        {
            try
            {
                if (__result == null || prefab == null) return;
                float now = Time.time;
                for (int i = 0; i < pending.Count; i++)
                {
                    PendingLaunch p = pending[i];
                    if (p.Prefab == prefab && now - p.Time < 30f)
                    {
                        pending.RemoveAt(i);
                        DroneRecord r = new DroneRecord();
                        r.Drone = __result;
                        r.Launcher = p.Launcher;
                        drones.Add(r);
                        string launcherName = p.Launcher != null ? p.Launcher.unitName : "?";
                        Log.LogInfo("Drone registered: " + __result.unitName + " launched by " + launcherName);
                        if (Instance != null && Instance.IsLocalCarrier(p.Launcher))
                            Instance.Toast(DroneName(__result) + " launched - press " + Instance.SwitchKey.Value + " to take control");
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("SpawnPostfix: " + e.Message);
            }
        }

        // =====================================================================
        // Update loop
        // =====================================================================

        private void Update()
        {
            // expire stale pending launches
            float now = Time.time;
            for (int i = pending.Count - 1; i >= 0; i--)
                if (now - pending[i].Time > 30f || now < pending[i].Time) pending.RemoveAt(i);

            NOPlayer player;
            if (!GameManager.GetLocalPlayer<NOPlayer>(out player) || player == null)
            {
                if (inDrone || (object)mothership != null) ResetSession();
                drones.Clear();
                return;
            }

            try
            {
                WatchSession(player);

                if (SwitchKey.Value.IsDown()) OnSwitchPressed(player);
                else if (NextKey.Value.IsDown()) OnCyclePressed(player, 1);
                else if (PrevKey.Value.IsDown()) OnCyclePressed(player, -1);
            }
            catch (Exception e)
            {
                Log.LogError("Drone control error: " + e);
                Toast("Drone control error - see BepInEx log");
            }
        }

        // Handles drone loss and carrier loss while a session is active.
        private void WatchSession(NOPlayer player)
        {
            if (!inDrone && (object)mothership == null) return;

            if (inDrone)
            {
                bool carrierGone = mothership == null || mothership.disabled;
                if (carrierGone)
                {
                    OnCarrierLost(player);
                    return;
                }
                if (controlledDrone == null || controlledDrone.disabled)
                {
                    Aircraft dead = controlledDrone;
                    Toast("Drone lost - returning to carrier");
                    ReturnToCarrier(player, dead, true);
                    return;
                }
                // someone else moved the player (respawn, mission end...)
                if (player.Aircraft != controlledDrone)
                {
                    Log.LogInfo("Player aircraft changed outside of drone control; ending session.");
                    ResetSession();
                }
            }
            else if (mothership != null && player.Aircraft != mothership)
            {
                ResetSession();
            }
        }

        private void OnSwitchPressed(NOPlayer player)
        {
            if (!CanUse(player)) return;

            if (inDrone)
            {
                string carrierName = DroneName(mothership);
                ReturnToCarrier(player, controlledDrone, false);
                Toast("Back in " + carrierName + " - drone handed to AI");
                return;
            }

            Aircraft current = player.Aircraft;
            if (current == null || current.disabled)
            {
                Toast("You need to be flying an aircraft");
                return;
            }

            List<Aircraft> list = GetDrones(current);
            if (list.Count == 0)
            {
                Toast("No drones launched from your aircraft yet");
                return;
            }

            Aircraft target = (lastDrone != null && list.Contains(lastDrone)) ? lastDrone : list[0];
            mothership = current;
            TakeControl(player, target);
        }

        private void OnCyclePressed(NOPlayer player, int dir)
        {
            if (!CanUse(player)) return;

            if (!inDrone)
            {
                // not in a drone yet: behave like the switch key
                OnSwitchPressed(player);
                return;
            }

            List<Aircraft> list = GetDrones(mothership);
            if (list.Count <= 1)
            {
                Toast("No other drones available");
                return;
            }
            int idx = list.IndexOf(controlledDrone);
            if (idx < 0) idx = 0;
            int next = ((idx + dir) % list.Count + list.Count) % list.Count;
            Aircraft target = list[next];
            if (target == controlledDrone) return;

            // TakeControl hands the current drone back to the AI before switching
            TakeControl(player, target);
        }

        private bool CanUse(NOPlayer player)
        {
            if (playerAircraftSetter == null)
            {
                Toast("Drone control is disabled (game update?) - see BepInEx log");
                return false;
            }
            if (!player.IsServer)
            {
                Toast("Drone control only works in single-player or when you are the host");
                return false;
            }
            return true;
        }

        // =====================================================================
        // Control handover
        // =====================================================================

        private void TakeControl(NOPlayer player, Aircraft drone)
        {
            Aircraft from = player.Aircraft;
            Pilot dronePilot = FirstPilot(drone);
            if (dronePilot == null)
            {
                Toast("That drone has no pilot component - can't control it");
                return;
            }

            // 1) put whatever we were flying on autopilot / AI
            if (from != null && from == mothership)
            {
                Pilot carrierPilot = FirstPilot(mothership);
                if (carrierPilot != null)
                {
                    if (holdState == null) holdState = new DroneOpsHoldState();
                    holdState.Configure(OrbitRadius.Value, MinHoldAltitudeAGL.Value, OrbitBank.Value, CarrierEvades.Value);
                    carrierPilot.SwitchState(holdState);
                }
                SetStatusDisplayVisible(mothership, false);
            }
            else if (from != null && from != drone && from != mothership)
            {
                ReleaseDrone(from);
            }

            // 2) make the drone the local player's aircraft
            playerAircraftSetter.Invoke(player, new object[] { drone });

            weAssignedAuthority = false;
            Mirage.NetworkIdentity id = drone.Identity;
            if (id != null && id.Owner == null && player.Owner != null)
            {
                id.AssignClientAuthority(player.Owner);
                weAssignedAuthority = true;
            }

            // remember the throttle the AI was using before the player state takes over
            ControlInputs droneInputs = drone.GetInputs();
            float aiThrottle = droneInputs != null ? droneInputs.throttle : 0.6f;

            player.AttachToAircraft(drone);
            dronePilot.SwitchState(dronePilot.playerState);
            CleanupDuplicateGloc(dronePilot);
            PrepareDroneForPlayer(drone, dronePilot, aiThrottle);

            // 3) HUD + camera
            AttachHudAndCamera(drone);

            controlledDrone = drone;
            lastDrone = drone;
            inDrone = true;

            List<Aircraft> list = GetDrones(mothership);
            int idx = list.IndexOf(drone);
            Toast("Controlling " + DroneName(drone) + " (" + (idx + 1) + "/" + list.Count + ")");
        }

        private void ReturnToCarrier(NOPlayer player, Aircraft drone, bool droneDead)
        {
            if (drone != null)
            {
                if (droneDead) ReleaseDeadDrone(drone);
                else ReleaseDrone(drone);
            }
            controlledDrone = null;
            inDrone = false;
            weAssignedAuthority = false;

            if (mothership == null) { ResetSession(); return; }

            playerAircraftSetter.Invoke(player, new object[] { mothership });
            player.AttachToAircraft(mothership);

            Pilot carrierPilot = FirstPilot(mothership);
            if (carrierPilot != null)
            {
                carrierPilot.SwitchState(carrierPilot.playerState);
                CleanupDuplicateGloc(carrierPilot);
            }
            SetStatusDisplayVisible(mothership, true);
            AttachHudAndCamera(mothership);

            mothership = null;
        }

        // Carrier destroyed while we were in a drone: hand everything back to the game.
        private void OnCarrierLost(NOPlayer player)
        {
            Aircraft drone = controlledDrone;
            if (drone != null && !drone.disabled) ReleaseDrone(drone);
            controlledDrone = null;
            inDrone = false;

            // (object) check: the carrier may already be a destroyed Unity object; the game expects
            // the player to still point at it so its normal "aircraft lost" flow runs.
            if ((object)mothership != null) playerAircraftSetter.Invoke(player, new object[] { mothership });
            if (mothership != null)
            {
                SetStatusDisplayVisible(mothership, true);
                CameraStateManager csm = SceneSingleton<CameraStateManager>.i;
                if (csm != null)
                {
                    csm.SetFollowingUnit(mothership);
                    csm.SwitchState(csm.orbitState != null ? (CameraBaseState)csm.orbitState : csm.cockpitState);
                }
            }
            mothership = null;
            Toast("Your carrier was destroyed");
            try { player.ShowMap(5f); } catch (Exception) { }
        }

        // Give a live drone back to its AI pilot.
        private void ReleaseDrone(Aircraft drone)
        {
            if (drone == null) return;
            Pilot p = FirstPilot(drone);
            if (p != null && !p.dead)
            {
                p.player = null;
                PilotBaseState ai = PickAiState(p);
                if (ai != null)
                {
                    p.SwitchState(ai);
                }
                else if (setStartingAiStateMethod != null)
                {
                    setStartingAiStateMethod.Invoke(p, null);
                }
            }
            RemoveAuthorityIfOurs(drone);
        }

        private void ReleaseDeadDrone(Aircraft drone)
        {
            if (drone == null) return;
            Pilot p = FirstPilot(drone);
            if (p != null) p.player = null;
            RemoveAuthorityIfOurs(drone);
        }

        private void RemoveAuthorityIfOurs(Aircraft drone)
        {
            if (!weAssignedAuthority || drone == null) return;
            weAssignedAuthority = false;
            try
            {
                Mirage.NetworkIdentity id = drone.Identity;
                if (id != null && id.Owner != null) id.RemoveClientAuthority();
            }
            catch (Exception e)
            {
                Log.LogWarning("RemoveClientAuthority: " + e.Message);
            }
        }

        private static PilotBaseState PickAiState(Pilot p)
        {
            if (p.pilotType == Pilot.PilotType.Helo || p.pilotType == Pilot.PilotType.Tiltwing)
            {
                if (p.AIHeloCombatState != null) return p.AIHeloCombatState;
            }
            if (p.AICombatState != null) return p.AICombatState;
            if (p.AIHeloCombatState != null) return p.AIHeloCombatState;
            return null;
        }

        private static void AttachHudAndCamera(Aircraft aircraft)
        {
            CombatHUD hud = SceneSingleton<CombatHUD>.i;
            if (hud != null) hud.SetAircraft(aircraft);

            CameraStateManager csm = SceneSingleton<CameraStateManager>.i;
            if (csm == null) return;
            CameraBaseState current = csm.currentState;
            CameraBaseState wanted = csm.cockpitState;
            if (current != null && (current == csm.chaseState || current == csm.orbitState)) wanted = current;
            csm.SetFollowingUnit(aircraft);
            csm.SwitchState(wanted);

            // The game only re-points the flight HUD when the camera enters cockpit view.
            // Do it always, so the HUD (and mods that follow it, e.g. NOAutopilot's
            // autothrottle) switch to the new aircraft even in chase/orbit view.
            FlightHud fh = SceneSingleton<FlightHud>.i;
            if (fh != null) fh.SetAircraft(aircraft);

            RepointHudGauges(aircraft);
        }

        // HUD gauges (throttle, fuel, speed, altitude, climb rate...) are bound to an aircraft once,
        // when the player's aircraft spawns, by HUDAppManager / MFDAppManager / PhysicalHUDAppManager.
        // Nothing re-binds them later, so do it here for both the classic and the physical HUD.
        private static void RepointHudGauges(Aircraft aircraft)
        {
            if (aircraft == null) return;
            HashSet<int> done = new HashSet<int>();
            int count = 0;

            count += RepointManager(typeof(HUDAppManager), aircraft, done, false);
            count += RepointManager(typeof(MFDAppManager), aircraft, done, false);
            count += RepointManager(typeof(NuclearOption.PhysicalHUD.PhysicalHUDAppManager), aircraft, done, true);

            // any gauges that are not owned by one of the managers
            try
            {
                HUDApp[] legacy = UnityEngine.Object.FindObjectsByType<HUDApp>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < legacy.Length; i++) count += InitApp(legacy[i], aircraft, done);
                NuclearOption.PhysicalHUD.PhysicalHUDApp[] phys = UnityEngine.Object.FindObjectsByType<NuclearOption.PhysicalHUD.PhysicalHUDApp>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < phys.Length; i++) count += InitApp(phys[i], aircraft, done);
            }
            catch (Exception e)
            {
                Log.LogWarning("HUD gauge scan: " + e.Message);
            }
            Log.LogInfo("HUD gauges re-bound to " + aircraft.unitName + ": " + count);
        }

        private static int RepointManager(Type managerType, Aircraft aircraft, HashSet<int> done, bool physical)
        {
            int count = 0;
            try
            {
                BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo aircraftField = managerType.GetField("aircraft", inst);
                FieldInfo appsField = managerType.GetField("apps", inst);
                FieldInfo hasAircraftField = managerType.GetField("hasAircraft", inst);
                UnityEngine.Object[] managers = UnityEngine.Object.FindObjectsByType(managerType, FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int m = 0; m < managers.Length; m++)
                {
                    UnityEngine.Object mgr = managers[m];
                    if (mgr == null) continue;
                    if (aircraftField != null) aircraftField.SetValue(mgr, aircraft);
                    if (hasAircraftField != null) hasAircraftField.SetValue(mgr, true);
                    Array apps = appsField != null ? appsField.GetValue(mgr) as Array : null;
                    if (apps == null) continue;
                    for (int i = 0; i < apps.Length; i++)
                        count += InitApp(apps.GetValue(i) as Component, aircraft, done);
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("HUD manager " + managerType.Name + ": " + e.Message);
            }
            return count;
        }

        private static int InitApp(Component app, Aircraft aircraft, HashSet<int> done)
        {
            if (app == null) return 0;
            if (!done.Add(app.GetInstanceID())) return 0;
            try
            {
                HUDApp legacy = app as HUDApp;
                if (legacy != null)
                {
                    legacy.Initialize(aircraft);
                    legacy.RefreshSettings();
                    return 1;
                }
                NuclearOption.PhysicalHUD.PhysicalHUDApp phys = app as NuclearOption.PhysicalHUD.PhysicalHUDApp;
                if (phys != null)
                {
                    phys.Initialize(aircraft);
                    phys.RefreshSettings();
                    return 1;
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("HUD gauge " + app.GetType().Name + ": " + e.Message);
            }
            return 0;
        }

        // The drone AI leaves auto-hover on in several flight phases. While it is on the game
        // ignores the player's throttle entirely, so switch it off and restore normal flight assist.
        // Then start the player's throttle where the AI had it, instead of the game's fixed 40%.
        private static void PrepareDroneForPlayer(Aircraft drone, Pilot pilot, float aiThrottle)
        {
            try
            {
                ControlsFilter cf = drone.GetControlsFilter();
                if (cf != null && cf.IsAutoHoverEnabled())
                {
                    cf.SetAutoHover(false);
                    Log.LogInfo("Auto-hover was on for " + drone.unitName + " - switched off so the throttle works.");
                }
                drone.SetFlightAssistToDefault();
            }
            catch (Exception e)
            {
                Log.LogWarning("Auto-hover reset: " + e.Message);
            }

            try
            {
                PilotPlayerState ps = pilot.playerState;
                if (ps == null || simulatedThrottleField == null) return;
                bool collective = collectiveField != null && (bool)collectiveField.GetValue(ps);
                if (collective) return; // VTOL collective: leave the game's own handling alone
                float t = Mathf.Clamp01(aiThrottle);
                float sim = PlayerSettings.throttleUseNegative ? (t * 2f - 1f) : t;
                simulatedThrottleField.SetValue(ps, sim);
            }
            catch (Exception e)
            {
                Log.LogWarning("Throttle hand-over: " + e.Message);
            }
        }

        // PilotPlayerState.EnterState adds a new GLOC component every time; keep only the live one.
        private static void CleanupDuplicateGloc(Pilot p)
        {
            if (p == null || glocField == null || p.playerState == null) return;
            try
            {
                GLOC keep = glocField.GetValue(p.playerState) as GLOC;
                GLOC[] all = p.gameObject.GetComponents<GLOC>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != keep) UnityEngine.Object.Destroy(all[i]);
            }
            catch (Exception e)
            {
                Log.LogWarning("GLOC cleanup: " + e.Message);
            }
        }

        private static void SetStatusDisplayVisible(Aircraft aircraft, bool visible)
        {
            if (aircraft == null || statusDisplayField == null) return;
            try
            {
                Component sd = statusDisplayField.GetValue(aircraft) as Component;
                if (sd != null) sd.gameObject.SetActive(visible);
            }
            catch (Exception) { }
        }

        private void ResetSession()
        {
            controlledDrone = null;
            mothership = null;
            inDrone = false;
            weAssignedAuthority = false;
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        private List<Aircraft> GetDrones(Aircraft carrier)
        {
            List<Aircraft> result = new List<Aircraft>();
            for (int i = drones.Count - 1; i >= 0; i--)
                if (drones[i].Drone == null) drones.RemoveAt(i);

            if (carrier == null) return result;
            FactionHQ hq = carrier.NetworkHQ;
            for (int i = 0; i < drones.Count; i++)
            {
                DroneRecord r = drones[i];
                Aircraft d = r.Drone;
                if (d == null || d.disabled || d == carrier) continue;
                Pilot p = FirstPilot(d);
                if (p == null || p.dead || p.ejected) continue;
                bool mine = r.Launcher == carrier;
                bool friendly = IncludeOtherLaunchers.Value && hq != null && d.NetworkHQ == hq;
                if (mine || friendly) result.Add(d);
            }
            return result;
        }

        private bool IsLocalCarrier(Unit launcher)
        {
            if (launcher == null) return false;
            NOPlayer player;
            if (!GameManager.GetLocalPlayer<NOPlayer>(out player) || player == null) return false;
            Aircraft a = player.Aircraft;
            return a != null && ((Unit)a == launcher || (Unit)mothership == launcher);
        }

        private static Pilot FirstPilot(Aircraft a)
        {
            if (a == null || a.pilots == null || a.pilots.Length == 0) return null;
            return a.pilots[0];
        }

        internal static string DroneName(Aircraft a)
        {
            if (a == null) return "aircraft";
            string type = (a.definition != null && !string.IsNullOrEmpty(a.definition.unitName)) ? a.definition.unitName : "Drone";
            return type;
        }

        internal void Toast(string text)
        {
            toastText = text;
            toastUntil = Time.unscaledTime + 3.5f;
            Log.LogInfo(text);
        }

        private void OnGUI()
        {
            if (!ShowOverlay.Value) return;
            if (toastStyle == null)
            {
                toastStyle = new GUIStyle(GUI.skin.label);
                toastStyle.fontSize = 18;
                toastStyle.fontStyle = FontStyle.Bold;
                toastStyle.alignment = TextAnchor.MiddleCenter;
                toastStyle.normal.textColor = new Color(0.55f, 1f, 0.55f, 1f);
                statusStyle = new GUIStyle(toastStyle);
                statusStyle.fontSize = 14;
                statusStyle.normal.textColor = new Color(1f, 0.85f, 0.35f, 1f);
            }

            if (inDrone && controlledDrone != null)
            {
                string s = "DRONE CONTROL - " + DroneName(controlledDrone) +
                           "   [" + SwitchKey.Value + "] back to carrier   [" + PrevKey.Value + "/" + NextKey.Value + "] cycle";
                DrawShadowed(new Rect(0, 40, Screen.width, 24), s, statusStyle);
            }
            if (toastText != null && Time.unscaledTime < toastUntil)
            {
                DrawShadowed(new Rect(0, 70, Screen.width, 30), toastText, toastStyle);
            }
        }

        private static void DrawShadowed(Rect r, string text, GUIStyle style)
        {
            Color c = style.normal.textColor;
            style.normal.textColor = new Color(0f, 0f, 0f, 0.8f);
            GUI.Label(new Rect(r.x + 1, r.y + 1, r.width, r.height), text, style);
            style.normal.textColor = c;
            GUI.Label(r, text, style);
        }
    }

    // =========================================================================
    // Carrier autopilot used while you fly a drone.
    // Planes fly a gentle circle centred on the spot where you swapped, holding altitude and a
    // safe speed. The circle is never tighter than the aircraft can fly at a shallow bank angle,
    // so it doesn't stall in the turn. Helicopters hover over the spot instead.
    // =========================================================================
    public class DroneOpsHoldState : PilotBaseState
    {
        private const float G = 9.81f;

        private float configRadius = 3000f;
        private float minAgl = 300f;
        private float bankDeg = 25f;
        private float bankAllowed = 35f;
        public const float MaxOrbitRadius = 8000f;

        // missile defence
        private bool evadeMissiles = true;
        private Missile threat;
        private float lastThreatTime = -999f;
        private Vector3 notchDir;
        private bool evading;
        private string seeker;
        private bool cmOn;
        private float cmTimer;
        private byte? cmIndex;
        private bool cmLogged;
        private const float EvadeHoldSeconds = 4f;   // keep notching this long after the warning ends

        private GlobalPosition center;
        private float radius;
        private float holdAlt;
        private float holdAgl;        // height above ground to keep (terrain-following)
        private float minSafeSpeed;
        private bool recovering;
        private float targetSpeed;
        private bool hover;
        private Vector3 heading;

        public DroneOpsHoldState()
        {
            stateDisplayName = "Drone ops orbit";
        }

        public void Configure(float orbitRadius, float minAltitudeAgl, float bankAngle, bool evade)
        {
            evadeMissiles = evade;
            configRadius = Mathf.Max(500f, orbitRadius);
            minAgl = Mathf.Max(50f, minAltitudeAgl);
            bankDeg = Mathf.Clamp(bankAngle, 10f, 45f);
        }

        public override void EnterState(Pilot p)
        {
            pilot = p;
            aircraft = p.aircraft;
            controlInputs = aircraft.GetInputs();
            stateDisplayName = "Drone ops orbit";

            GlobalPosition pos = GlobalPositionExtensions.GlobalPosition(aircraft);
            Vector3 fwd = aircraft.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            fwd.Normalize();
            heading = fwd;

            // circle around the exact point where you swapped
            center = pos;
            holdAlt = pos.y;
            if (aircraft.radarAlt < minAgl) holdAlt += (minAgl - aircraft.radarAlt);
            // follow the terrain at the height above ground you swapped at (at least the minimum)
            holdAgl = Mathf.Clamp(aircraft.radarAlt, minAgl, 2500f);
            recovering = false;

            hover = p.pilotType == Pilot.PilotType.Helo;
            threat = null;
            lastThreatTime = -999f;
            evading = false;
            seeker = null;
            cmOn = false;
            cmTimer = 0f;
            cmIndex = null;
            cmLogged = false;

            // ---- safe speed ----
            // Only AircraftParameters.takeoffSpeed is used: the game's own AI compares it against the
            // aircraft's velocity in m/s. (AircraftInfo.stallSpeed is display-only and NOT in m/s,
            // which is what produced the giant 34 km orbit in 1.0.4.)
            float takeoff = 0f;
            try
            {
                AircraftParameters ap = aircraft.GetAircraftParameters();
                if (ap != null) takeoff = ap.takeoffSpeed;
            }
            catch (Exception) { }
            if (takeoff < 0f || takeoff > 150f) takeoff = 0f; // ignore anything implausible

            float minSafe = Mathf.Max(60f, takeoff * 1.3f);
            float current = aircraft.speed;
            if (current > 400f) current = 400f;
            targetSpeed = Mathf.Max(current, minSafe);
            minSafeSpeed = minSafe;

            // ---- circle size: configured size, widened for a gentle bank, but never huge ----
            float maxRadius = Mathf.Max(configRadius, MaxOrbitRadius);
            float bankRad = bankDeg * Mathf.Deg2Rad;
            float physicsRadius = targetSpeed * targetSpeed / (G * Mathf.Tan(bankRad)) * 1.2f;
            radius = Mathf.Clamp(physicsRadius, configRadius, maxRadius);

            // if the speed is too high for the capped circle at the configured bank, allow a bit more bank
            float neededBank = Mathf.Atan(targetSpeed * targetSpeed * 1.2f / (G * radius)) * Mathf.Rad2Deg;
            bankAllowed = Mathf.Clamp(Mathf.Max(bankDeg, neededBank) + 10f, 20f, 50f);

            if (DroneControlPlugin.Log != null)
                DroneControlPlugin.Log.LogInfo(string.Format(
                    "Carrier orbit: radius {0:0} m, speed {1:0} m/s (current {2:0}, min safe {3:0}), bank limit {4:0} deg, {5:0} m above ground (terrain following)",
                    radius, targetSpeed, aircraft.speed, minSafe, bankAllowed, holdAgl));
        }

        public override void UpdateState(Pilot p)
        {
        }

        public override void FixedUpdateState(Pilot p)
        {
            if (aircraft == null || aircraft.disabled) return;
            Autopilot ap = aircraft.autopilot;
            if (ap == null) return;

            bool defending = evadeMissiles && UpdateMissileDefence();

            if (hover && !defending)
            {
                ap.Hover(new GlobalPosition(center.x, holdAlt, center.z), -100f, heading);
                return;
            }

            GlobalPosition pos = GlobalPositionExtensions.GlobalPosition(aircraft);
            float groundY = pos.y - aircraft.radarAlt;
            float vs = 0f;
            try { if (aircraft.rb != null) vs = aircraft.rb.linearVelocity.y; } catch (Exception) { }

            // ---- ground avoidance: overrides everything else ----
            // too low, or low and sinking fast -> wings level, full power, climb
            float lowLimit = Mathf.Max(120f, minAgl * 0.5f);
            bool danger = aircraft.radarAlt < lowLimit ||
                          (aircraft.radarAlt < minAgl && vs < -15f) ||
                          (vs < 0f && aircraft.radarAlt + vs * 6f < 60f);     // ground within ~6 s
            if (danger && !recovering)
            {
                recovering = true;
                if (DroneControlPlugin.Instance != null) DroneControlPlugin.Instance.Toast("Carrier: PULL UP - terrain");
                if (DroneControlPlugin.Log != null)
                    DroneControlPlugin.Log.LogInfo(string.Format("Carrier ground avoidance: {0:0} m above ground, sinking {1:0} m/s", aircraft.radarAlt, -vs));
            }
            else if (recovering && aircraft.radarAlt > minAgl && vs > -2f)
            {
                recovering = false;
            }
            if (recovering)
            {
                Vector3 f = aircraft.transform.forward;
                f.y = 0f;
                if (f.sqrMagnitude < 0.01f) f = heading;
                f.Normalize();
                GlobalPosition climb = new GlobalPosition(pos.x + f.x * 2500f, groundY + holdAgl + 300f, pos.z + f.z * 2500f);
                ap.AutoAim(climb, false, false, false, 1f, 15f, true, holdAgl, Vector3.zero);
                if (controlInputs != null)
                {
                    controlInputs.throttle = 1f;
                    controlInputs.brake = 0f;
                }
                return;
            }

            if (defending)
            {
                // ---- notch: fly side-on to the missile at full power, still following terrain ----
                float notchBank = aircraft.speed < minSafeSpeed * 1.15f ? 40f : 55f;
                GlobalPosition nd = new GlobalPosition(pos.x + notchDir.x * 3000f, groundY + holdAgl, pos.z + notchDir.z * 3000f);
                ap.AutoAim(nd, false, false, false, 1f, notchBank, true, holdAgl, Vector3.zero);
                if (controlInputs != null)
                {
                    controlInputs.throttle = 1f;
                    controlInputs.brake = 0f;
                }
                return;
            }

            // ---- circle guidance (clockwise / right-hand orbit) ----
            // After a notch the carrier is usually off the circle; this same guidance steers it
            // back onto the ORIGINAL circle around the swap point (up to 60 degrees inbound).
            Vector3 offset = new Vector3(pos.x - center.x, 0f, pos.z - center.z);
            float dist = offset.magnitude;
            Vector3 radial;
            if (dist < 1f)
            {
                // sitting on the centre: treat "left of the nose" as outward so we start flying forward
                radial = new Vector3(-heading.z, 0f, heading.x);
            }
            else
            {
                radial = offset / dist;
            }
            Vector3 tangent = Vector3.Cross(Vector3.up, radial).normalized;

            // steer in if outside the circle, out if inside, limited to 60 degrees off the tangent
            float err = Mathf.Clamp((dist - radius) / (radius * 0.35f), -1.7f, 1.7f);
            Vector3 dir = (tangent - radial * err).normalized;

            float lookahead = Mathf.Max(1500f, radius * 0.5f);
            GlobalPosition dest = new GlobalPosition(pos.x + dir.x * lookahead, groundY + holdAgl, pos.z + dir.z * lookahead);

            // terrain following (same mode the game's AI transports use) at holdAgl above ground
            ap.AutoAim(dest, false, false, false, 0.6f, bankAllowed, true, holdAgl, Vector3.zero);

            // ---- speed hold ----
            if (controlInputs != null)
            {
                float speedErr = targetSpeed - aircraft.speed;
                float t = controlInputs.throttle + speedErr * 0.05f * Time.fixedDeltaTime;
                if (aircraft.speed < targetSpeed * 0.85f) t = 1f; // getting slow: full power
                controlInputs.throttle = Mathf.Clamp(t, 0.15f, 1f);
                controlInputs.brake = 0f;
            }
        }

        // Returns true while the carrier should be notching.
        private bool UpdateMissileDefence()
        {
            float now = Time.time;
            Missile m = null;
            MissileWarning mw = null;
            try { mw = aircraft.GetMissileWarningSystem(); } catch (Exception) { }
            bool warning = mw != null && mw.TryGetNearestIncoming(out m) && m != null && !m.disabled;

            if (warning)
            {
                if (m != threat)
                {
                    threat = m;
                    seeker = null;
                    try
                    {
                        CountermeasureManager cmm = aircraft.countermeasureManager;
                        // selects flares / chaff / jammer for this seeker - and also switches countermeasures OFF
                        if (cmm != null) seeker = cmm.ChooseCountermeasure(m);
                        cmIndex = (cmm != null && !string.IsNullOrEmpty(seeker)) ? cmm.activeIndex : (byte?)null;
                        cmOn = false;      // the game just turned the trigger off
                        cmLogged = false;
                    }
                    catch (Exception) { seeker = null; }
                    if (!evading && DroneControlPlugin.Instance != null)
                        DroneControlPlugin.Instance.Toast("Carrier: missile inbound - notching" +
                            (string.IsNullOrEmpty(seeker) ? "" : " (" + seeker + ")"));
                    if (DroneControlPlugin.Log != null)
                        DroneControlPlugin.Log.LogInfo("Carrier evading missile, seeker=" + (seeker ?? "?"));
                }
                lastThreatTime = now;

                // side-on to the missile, choosing the side closest to where we're already going
                Vector3 los = m.transform.position - aircraft.transform.position;
                los.y = 0f;
                if (los.sqrMagnitude > 1f)
                {
                    Vector3 perp = new Vector3(los.z, 0f, -los.x).normalized;
                    Vector3 vel = aircraft.transform.forward;
                    try { if (aircraft.rb != null) vel = aircraft.rb.linearVelocity; } catch (Exception) { }
                    vel.y = 0f;
                    if (Vector3.Dot(perp, vel) < 0f) perp = -perp;
                    notchDir = perp;
                }
            }

            evading = (now - lastThreatTime) < EvadeHoldSeconds;
            UpdateCountermeasures(warning, now);

            if (!evading && threat != null)
            {
                threat = null;
                if (DroneControlPlugin.Instance != null)
                    DroneControlPlugin.Instance.Toast("Carrier: threat clear - back to orbit");
                if (DroneControlPlugin.Log != null) DroneControlPlugin.Log.LogInfo("Carrier threat clear, resuming orbit.");
            }
            return evading && notchDir.sqrMagnitude > 0.5f;
        }

        // Flares are fired in short bursts; chaff / jammer stays on while the missile is tracking.
        private void UpdateCountermeasures(bool warning, float now)
        {
            if (aircraft.countermeasureManager == null || string.IsNullOrEmpty(seeker) || !cmIndex.HasValue || !warning)
            {
                SetCountermeasures(false);
                return;
            }
            bool wantOn;
            if (seeker == "IR")
            {
                cmTimer += Time.fixedDeltaTime;
                if (cmTimer > 1.2f) cmTimer = 0f;
                wantOn = cmTimer < 0.35f;
            }
            else
            {
                wantOn = true;   // radar missile: keep the jammer / chaff running
            }
            SetCountermeasures(wantOn);
        }

        // Checks the aircraft's real trigger state every tick (like the game's AI does) instead of
        // trusting a cached flag, and keeps the chosen station selected.
        private void SetCountermeasures(bool on)
        {
            if (aircraft == null) return;
            try
            {
                CountermeasureManager cmm = aircraft.countermeasureManager;
                bool triggerOn = aircraft.countermeasureTrigger;
                bool stationOk = cmm == null || !cmIndex.HasValue ||
                                 (cmm.activeIndex.HasValue && cmm.activeIndex.Value == cmIndex.Value);
                if (on)
                {
                    if (!triggerOn || !stationOk)
                    {
                        aircraft.Countermeasures(true, cmIndex);
                        if (!cmLogged && DroneControlPlugin.Log != null)
                        {
                            cmLogged = true;
                            DroneControlPlugin.Log.LogInfo("Carrier countermeasures ON: " + seeker + " -> station " +
                                (cmIndex.HasValue ? cmIndex.Value.ToString() : "?"));
                        }
                    }
                }
                else if (triggerOn && cmOn)
                {
                    // only release a trigger we pressed ourselves
                    aircraft.Countermeasures(false, cmm != null ? cmm.activeIndex : (byte?)null);
                }
                cmOn = on;
            }
            catch (Exception e)
            {
                if (DroneControlPlugin.Log != null) DroneControlPlugin.Log.LogWarning("Countermeasures: " + e.Message);
            }
        }

        public override void LeaveState()
        {
            if (cmOn) SetCountermeasures(false);
            threat = null;
            evading = false;
        }
    }
}
