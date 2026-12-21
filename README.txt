DRONE CONTROL - Nuclear Option BepInEx mod
==========================================

Fly the drones your C-75 drops. While you fly a drone, your C-75 flies itself.

INSTALL / BUILD
  1. Open  Nuclear Option\BepInEx\plugins\DroneControl\source
  2. Double-click build.bat. It builds DroneControl.dll into the DroneControl folder.
     It uses the C# compiler that comes with Windows, so you don't need to install anything.
  3. Start the game.

HOTKEYS (defaults - change them in the F1 Configuration Manager, or in
BepInEx\config\com.dronecontrol.nuclearoption.cfg)
  \   Switch: take control of a drone you launched / go back to the C-75.
      When you leave a drone, its AI pilot takes over again.
  F9  Next drone (the drone you leave goes back to the AI).
  F7  Previous drone.

WHAT HAPPENS
  - Launch drones from your C-75 the normal way. The mod remembers which aircraft
    launched each drone.
  - When you switch to a drone, your C-75 circles the spot where you swapped
    (right-hand turns, 3 km radius minimum, 8 km maximum) at a safe speed, well
    above stall. It follows the terrain at the height above ground you swapped at
    (at least 300 m), so hills don't catch it. If it gets too close to the ground,
    it automatically levels its wings and climbs at full power.
    Helicopters hover in place instead.
  - If a missile is fired at the C-75 while you're in a drone, it notches (turns
    side-on to the missile at full power) and fires flares in bursts, or chaff /
    jammer for radar missiles. About 4 seconds after the warning clears, it flies
    back onto its original circle.
  - You get the drone's HUD, weapons, and camera, just like a normal aircraft.
  - If your drone is destroyed, you are put back in the C-75 automatically.
  - If the C-75 is destroyed while you're in a drone, you get the normal
    "aircraft lost" flow.

LIMITS
  - Single-player or when YOU are the host only. Drones are AI aircraft the server owns,
    so a client in someone else's server can't take them over.
  - Only drones launched after the mod loaded can be tracked.
  - The damage/status panel is hidden while you fly a drone.
  - The C-75's missile evasion is basic (notch + countermeasures). Don't park it
    over heavy air defences.

OPTIONS (config file)
  Include drones from other friendly aircraft  (false) - also control drones from AI C-75s
  Orbit radius (m)                             (3000) - minimum; widens if needed
  Orbit bank angle (deg)                       (25)   - lower = wider, gentler
  Minimum altitude above ground (m)            (300)
  Evade missiles                               (true)
  Show on-screen status                        (true)

Log messages show up in BepInEx\LogOutput.log tagged "Drone Control".
