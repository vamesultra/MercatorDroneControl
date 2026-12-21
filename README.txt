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
    (right-hand turns, 3 km radius minimum), holding altitude. It flies at a safe
    speed, well above stall. The circle widens automatically so the bank never
    goes over 25 degrees, so it won't turn tight enough to stall. It climbs to at
    least 300 m above the ground. Helicopters hover in place instead.
  - You get the drone's HUD, weapons, and camera, just like a normal aircraft.
  - If your drone is destroyed, you are put back in the C-75 automatically.
  - If the C-75 is destroyed while you're in a drone, you get the normal
    "aircraft lost" flow.

LIMITS
  - Single-player or when YOU are the host only. Drones are AI aircraft the server owns,
    so a client in someone else's server can't take them over.
  - Only drones launched after the mod loaded can be tracked.
  - The damage/status panel is hidden while you fly a drone.
  - Your C-75's autopilot doesn't dodge missiles. Park it somewhere safe before you switch.

OPTIONS (config file)
  Include drones from other friendly aircraft  (false) - also control drones from AI C-75s
  Orbit radius (m)                             (3000) - minimum; widens if needed
  Orbit bank angle (deg)                       (25)   - lower = wider, gentler
  Minimum altitude above ground (m)            (300)
  Show on-screen status                        (true)

Log messages show up in BepInEx\LogOutput.log tagged "Drone Control".
