# WebcamMasks for R.E.P.O.

Your live webcam on your robot's face. Everyone in the lobby who has the mod sees everyone.

Install from Thunderstore / r2modman: https://thunderstore.io/c/repo/p/Ancked/WebcamMasks/

![Preview 1](media/clip2.gif) ![Preview 2](media/clip1.gif)

## What happens with your webcam (privacy)

The full source is in [`src/`](src), so you can check all of this yourself.

- **When the camera is on:** only while you wear the mask (F9) or have the F8 window open, and only if "Webcam on" is ticked. Untick it or press F9 and the camera is released.
- **Where the video goes:** only to the other players in your current lobby who also have the mod, through the game's own multiplayer connection (Photon `RaiseEvent` to "others in room", see `TrySend` in [`src/WebcamManager.cs`](src/WebcamManager.cs)). That is the mod's only network call.
- **What is sent:** a small cropped square of your face (128x128 JPEG, 2-3 KB) a few times per second, plus your placement settings. Not your full webcam picture.
- **Nothing is saved or uploaded anywhere else.** No files written, no servers, no analytics.
- **Face tracking runs locally** on your PC (a tiny built-in detector, no AI service, no internet).

## How it works
- `WebcamManager.cs` - opens the webcam, frames your face, sends and receives frames, the F8 window
- `FaceTracker.cs` - local face finder used by auto-frame
- `MaskDisplay.cs` - draws faces on robots: head texture, flat mask, screen head
- `Plugin.cs` - settings and startup

## Build
.NET SDK, then `dotnet build -c Release` in `src/`. It references the game's DLLs from your R.E.P.O. install (`GameDir` in the csproj) and BepInEx 5 (`BepInExCore`, point it at your BepInEx `core` folder).

Made with the help of an AI coding assistant (Claude). MIT licensed.
