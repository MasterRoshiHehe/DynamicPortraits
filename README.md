# DynamicPortraits
Dynamic Portraits for DFU

## Click areas (1.2.0)
NPCs whose NPC Flat Replacer record has a `PortraitFocus` → `Lower` square (set in the Weeberfall Editor) choose
their portrait by where you clicked on the sprite: inside the square = Lower (`_Low`) portrait, anywhere else = Upper.
NPCs without a Lower square keep the camera-pitch rule. Other mods can read the result from
`DynamicPortraitsMain`: `HasClick`, `ClickU`, `ClickV` (0..1 on the billboard, V from the top), `ClickHW`,
`ClickLower` (null = no square), `LowerX/LowerY/LowerSize`, and switch the feature with `ClickLowerEnabled`.

## Dialogue mood (1.3.0)
The portrait mood starts at the reputation mood and can shift during a conversation: two lost reaction rolls in a
row = angry (`_Ang`), two won = happy (`_Hap`). It resets when the window closes. Settings: Mood > ShiftFromDialogue,
Mood > AllowExternal (both on by default). Other mods can call, by reflection on `DynamicPortraits.DynamicPortraitsMain`
(static, `MoodApiVersion` = 1): `SetMood("Ang"|"Hap"|"", seconds)` (seconds <= 0: until the window closes),
`ClearMood()`, `PlayReaction("Win"|"Los"|"Grt")`. Calls with no talk window open are ignored.

## Lower / Upper API (1.4.0)
Other mods can switch the open conversation between the Lower and Upper portrait: static `SetLower(bool)` on
`DynamicPortraits.DynamicPortraitsMain` (`LowerApiVersion` = 1). The choice holds until the talk window closes.
`IsLower` tells the current mode, `LowerSwitchCount` goes up on every switch. DP only swaps the frames (a running
reaction is dropped); fades and camera moves are up to the caller. Used by Conversation Mode's "Eyes up here".
