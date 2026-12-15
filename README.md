# DynamicPortraits
Dynamic Portraits for DFU

## Click areas (1.2.0)
NPCs whose NPC Flat Replacer record has a `PortraitFocus` → `Lower` square (set in the Weeberfall Editor) choose
their portrait by where you clicked on the sprite: inside the square = Lower (`_Low`) portrait, anywhere else = Upper.
NPCs without a Lower square keep the camera-pitch rule. Other mods can read the result from
`DynamicPortraitsMain`: `HasClick`, `ClickU`, `ClickV` (0..1 on the billboard, V from the top), `ClickHW`,
`ClickLower` (null = no square), `LowerX/LowerY/LowerSize`, and switch the feature with `ClickLowerEnabled`.
