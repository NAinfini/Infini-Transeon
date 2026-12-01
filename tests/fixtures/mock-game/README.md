Mock Game: capture target for overlay end-to-end tests. Open as its own window (title "Mock Game"):
`msedge --app=file:///<repo>/tests/fixtures/mock-game/index.html --window-size=1280,720`
Keys: 1-6 scene (1 JP dialog, 2 EN parchment, 3 subtitles on busy scene, 4 RPG HUD, 5 vertical JP, 6 JP dialog over animated clouds); Space/click next line; A auto-advance 3 s.
H hides all text only (boxes and backgrounds unchanged); G cycles fixed seeds (same seed = identical pixels); F1 help corner (off by default).
URL params for scripted runs: `?scene=1..6&seed=0..7&hide=1&freeze=1` (freeze stops the scene 6 animation at t=0).
