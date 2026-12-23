using UnityEngine;
using UnityEngine.Networking;
using System;
using System.Linq; 
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity; 
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
using DaggerfallWorkshop.Utility.AssetInjection;
using DaggerfallWorkshop.Game.Utility.ModSupport;
using DaggerfallConnect.Arena2; 
using DaggerfallWorkshop;
using FullSerializer;

namespace DynamicPortraits
{
    public class DynamicPortraitsMain : MonoBehaviour
    {
        public static DynamicPortraitsMain Instance { get; private set; }
        static Mod mod;

        // --- CONFIGURATION ---
        const int AngryThreshold = -10;        
        const int HappyThreshold = 40;   
        
        // NEW NAMING SCHEME
        const string Tag_Ang = "_Ang";
        const string Tag_Hap = "_Hap";
        const string Tag_Low = "_Low";
        const string Tag_Ovl = "_Ovl";
        const string Tag_Win = "_Win";
        const string Tag_Los = "_Los";
		const string Tag_Grt = "_Grt";

        // Generic Defaults
        const string GenericWin = "Ovl_Win";
        const string GenericLos = "Ovl_Los";

        const float FeedbackDuration = 1.5f; 
        
        // DYNAMIC ANGLE CONFIGURATION
        const float DistFar = 2.0f;
        const float DistNear = 0.1f;
        const float AngleFar = -0.60f; 
        const float AngleNear = -0.75f;
        // ---------------------

        const int MaxFramesPerPortrait = 100;
        const float FrameTime = 0.20f;
        const string OverlayTag = "DynamicPortraitOverlay"; 
        const string CustomTexTag = "DynamicPortrait_Custom"; 

        static readonly string[] PortraitCifCandidates =
        {
            "CHLD00I0.RCI",
            "FACES.CIF",
            "TFAC00I0.RCI",
        };

        // --- STATE ---
        AudioSource audioSource;
        PortraitAnimation activeAnimation;
        DaggerfallTalkWindow currentTalkWindow;
        DaggerfallTalkWindow.FacePortraitArchive currentArchive;
        int currentRecordId;
        
        // Override State
        float overrideTimer = 0f;
		float currentVisualDuration = 0f;
        
        // Enum to track what kind of reaction is currently playing (for interrupt logic)
        enum ReactionType { None, Win, Los };
        ReactionType currentReactionState = ReactionType.None;

        List<Texture2D> overridePortraitFrames = null; 
        List<Texture2D> overrideOverlayFrames = null; 
        int overrideFrameIndex = 0;
        float overrideFrameTimer = 0f;

        Panel activeOverlayPanel = null;

        // Mode State
        public static bool isLowerMode = false; 

        bool hasPendingRequest;
        Coroutine activeLoadCoroutine; 

        // 1.14.0 (user 12-23 06:33 local via CM: "if the portrait is animated, make sure the animation is paused the second
        // the touch is initiated"): CM's open-hand Touch holds the portrait still. Frames stop changing (idle loop and reaction
        // overrides); mood / pose swaps still show. Called by reflection from CM (DpMood.SetAnimationPaused); cleared when
        // no talk window is open.
        static bool animPaused;
        public static bool AnimationPaused { get { return animPaused; } }
        public static void SetAnimationPaused(bool paused)
        {
            if (animPaused == paused) return;
            animPaused = paused;
            Debug.Log("[DynamicPortraits] Portrait animation " + (paused ? "paused (touch)." : "resumed."));
        }

        class PortraitAnimation
        {
            public Panel panel;
            public List<Texture2D> loopFrames;
            public int currentFrame;
            public float timer;

            public void Tick(float dt)
            {
                if (panel == null || loopFrames == null || loopFrames.Count == 0) return;
                
                if (loopFrames.Count == 1) 
                {
                    if (panel.BackgroundTexture != loopFrames[0])
                        panel.BackgroundTexture = loopFrames[0];
                    return; 
                }

                timer += dt;
                if (timer < FrameTime) return;
                timer -= FrameTime;
                currentFrame = (currentFrame + 1) % loopFrames.Count;
                if (loopFrames[currentFrame] != null)
                    panel.BackgroundTexture = loopFrames[currentFrame];
            }
        }

		[Invoke(StateManager.StateTypes.Start, 0)]
        public static void Init(InitParams initParams)
        {
            mod = initParams.Mod;
            var go = new GameObject("DynamicPortraits");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<DynamicPortraitsMain>();
            
            Instance.audioSource = go.AddComponent<AudioSource>();
            Instance.audioSource.playOnAwake = false;
            Instance.audioSource.loop = false;

            try
            {
                mod.LoadSettingsCallback = Instance.LoadMoodSettings;
                mod.LoadSettings();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[DynamicPortraits] Settings not loaded, using defaults: " + e.Message);
            }

            // 1.14.0: sidecar keys DP never reads (big body masks, hand-set outfit tags) are not merged into the NPCFR text
            NpcSidecar.Skip = new[] { "BodyMask", "BodyMaskCen", "Outfit", "OutfitCen" };

            // v1.6.3: patched from Update after Daggerfall.Harmony's start-up wipe (see HarmonyLoader.NotBeforeFrame).
            HarmonyLoader.NotBeforeFrame = Time.frameCount + 2;

            mod.IsReady = true;
            Debug.Log("[DynamicPortraits] Initialized (Standalone Mode), version " + (mod != null ? mod.ModInfo.ModVersion : "?") + ".");
        }

void Update()
        {
            float dt = Time.unscaledDeltaTime;
            if (!HarmonyLoader.Patched && Time.realtimeSinceStartup >= HarmonyLoader.NextTry)
                HarmonyLoader.ApplyPatches();
            HarmonyLoader.Guard.Tick();   // 1.8.0: our patches still in place?
            if (DaggerfallUI.Instance == null || !(DaggerfallUI.UIManager.TopWindow is DaggerfallTalkWindow))
            {
                lastFrameWithoutTalk = Time.frameCount;
                if (animPaused && currentTalkWindow == null) SetAnimationPaused(false);   // 1.14.0: never stays paused after the talk
            }
            float adt = animPaused ? 0f : dt;   // 1.14.0: frame time for the animation (0 while CM's touch holds it)
            TickCensor();
            TickPreload();
            // v1.4.2: read the click areas (all NPCFR JSONs) once in the game, not on the first conversation.
            if (clickRecords == null && Time.realtimeSinceStartup > 10f && GameManager.Instance != null && GameManager.Instance.IsPlayingGame()
                && DaggerfallUI.Instance != null && DaggerfallUI.UIManager.TopWindow is DaggerfallHUD)
            {
                var pw = System.Diagnostics.Stopwatch.StartNew();
                LoadClickRecords();
                Debug.Log(string.Format("[DynamicPortraits] Click areas preloaded in {0:0.0} ms.", pw.Elapsed.TotalMilliseconds));
            }

            if (overrideTimer > 0)
            {
                overrideTimer -= dt;

                overrideFrameTimer += adt;
                if (overrideFrameTimer >= FrameTime)
                {
                    overrideFrameTimer -= FrameTime;
                    overrideFrameIndex++; 
                }

                // --- FIX STARTS HERE ---
                // We must check if the timer is STILL > 0 after the subtraction above.
                // If it hit 0 this frame, we skip this block to avoid the 1-frame flicker.
                if (overrideTimer > 0)
                {
                    // Update Overlay Panel
                    if (activeOverlayPanel != null && overrideOverlayFrames != null && overrideOverlayFrames.Count > 0)
                    {
                        int ovlIdx = overrideFrameIndex % overrideOverlayFrames.Count;
                        activeOverlayPanel.BackgroundTexture = overrideOverlayFrames[ovlIdx];
                    }

				// Update Main Portrait Panel
                    if (overridePortraitFrames != null && overridePortraitFrames.Count > 0 && activeAnimation != null && activeAnimation.panel != null)
                    {
                        int repIdx = overrideFrameIndex % overridePortraitFrames.Count;

                        // ANTI-FLICKER: If less than 1 frame of time remains, force display to the LAST frame.
                        // This prevents the animation from wrapping back to Frame 0 (Start) for a split second
                        // right before the timer cuts it off.
                        if (overrideTimer < FrameTime)
                        {
                            repIdx = overridePortraitFrames.Count - 1;
                        }

                        activeAnimation.panel.BackgroundTexture = overridePortraitFrames[repIdx];
                    }
                    else if (activeAnimation != null)
                    {
                        // FALLBACK: Keep Idle Animation running if we have audio but no visual override
                        activeAnimation.Tick(adt);
                    }
                }
                // --- FIX ENDS HERE ---

                if (overrideTimer <= 0)
                {
                    // CHECK: Did we actually have override graphics?
                    bool hadVisualOverride = (overridePortraitFrames != null && overridePortraitFrames.Count > 0);

                    overrideTimer = 0;
                    CleanupTextures(true); 
                    overridePortraitFrames = null;
                    overrideOverlayFrames = null;
                    currentReactionState = ReactionType.None; 
                    if (audioSource.isPlaying) audioSource.Stop();
                    
                    if (hadVisualOverride || (moodDirty && !MoodIrrelevant) || poseDirty)   // v1.11.0: a pose set during it
                    {
                        moodDirty = false; poseDirty = false;
                        RefreshVisuals(); 
                    }
                    moodDirty = false;
                }
            }
            else
            {
                if (activeAnimation != null) 
                    activeAnimation.Tick(adt);
                if ((moodDirty || poseDirty) && currentTalkWindow != null && !audioSource.isPlaying)
                {
                    bool reload = poseDirty || !MoodIrrelevant;   // v1.11.0: an Upper mood change doesn't reload a posed Lower
                    moodDirty = false; poseDirty = false;
                    if (reload) RefreshVisuals();
                }
            }

            TickMoodExpiry();
            TickLook();   // v1.7.0

            // v1.7.2 (audit): a refused NPC without Conversation Mode never gets its talk window pushed; don't load for it
            if (hasPendingRequest && activeAnimation == null && activeLoadCoroutine == null
                && currentTalkWindow != null && DaggerfallUI.UIManager != null && DaggerfallUI.UIManager.ContainsWindow(currentTalkWindow))
                InitializeWindowContent();

            if (currentTalkWindow != null)
            {
                var ui = DaggerfallUI.UIManager;
                // v1.4.1: a window pushed over the conversation (quest offer, message box, shop) does not end it.
                // Only a talk window that has left the window stack is closed; before, a covering window reset
                // Lower/Upper (incl. SetLower), the mood and the click, so the portrait jumped when it came back.
                if (ui == null || !ui.ContainsWindow(currentTalkWindow))
                {
                    CleanupWindow(currentTalkWindow);
                    loadGen++; audioGen++;   // 1.8.0: loads still running for this window stop

                    if (audioSource.isPlaying) audioSource.Stop();

                    currentTalkWindow = null;
                    activeAnimation = null;
                    activeOverlayPanel = null;
                    hasPendingRequest = false;
                    overridePortraitFrames = null;
                    overrideOverlayFrames = null;
                    currentReactionState = ReactionType.None;
                    isLowerMode = false;
                    lowerOverride = null;
                    lowerPose = null; poseDirty = false;   // v1.11.0
                    ResetMood();
                }
            }
        }
        void CleanupWindow(DaggerfallTalkWindow window)
        {
            if (activeLoadCoroutine != null)
            {
                StopCoroutine(activeLoadCoroutine);
                activeLoadCoroutine = null;
            }

            if (window == null || window.NativePanel == null) return;

            void RecursiveDestroy(Panel p)
            {
                List<BaseScreenComponent> toRemove = new List<BaseScreenComponent>();
                foreach (BaseScreenComponent child in p.Components)
                {
                    if (child.Tag != null && child.Tag.Equals(OverlayTag))
                        toRemove.Add(child);
                    else if (child is Panel childPanel)
                        RecursiveDestroy(childPanel);
                }
                foreach (BaseScreenComponent bad in toRemove) p.Components.Remove(bad);
            }

            try { RecursiveDestroy(window.NativePanel); }
            catch (Exception e) { Debug.LogError($"[DynamicPortraits] Cleanup Error: {e.Message}"); }

            CleanupTextures(false);
        }

        void CleanupTextures(bool reactionsOnly)
        {
            if (overrideOverlayFrames != null)
            {
                foreach (var tex in overrideOverlayFrames)
                    if (tex != null && tex.name == CustomTexTag) Destroy(tex);
                overrideOverlayFrames.Clear();
            }

            if (overridePortraitFrames != null)
            {
                foreach (var tex in overridePortraitFrames)
                    if (tex != null && tex.name == CustomTexTag) Destroy(tex);
                overridePortraitFrames.Clear();
            }

            if (activeOverlayPanel != null && activeOverlayPanel.BackgroundTexture != null)
            {
                if (activeOverlayPanel.BackgroundTexture.name == CustomTexTag)
                    Destroy(activeOverlayPanel.BackgroundTexture);
            }

            if (reactionsOnly) return;

            if (activeAnimation != null && activeAnimation.loopFrames != null)
            {
                foreach (var tex in activeAnimation.loopFrames)
                    if (tex != null && tex.name == CustomTexTag) Destroy(tex);
                activeAnimation.loopFrames.Clear();
            }
        }

        public void OnPortraitSet(DaggerfallTalkWindow talkWindow, DaggerfallTalkWindow.FacePortraitArchive archive, int recordId)
        {
            // v1.5.0 (user: Upper portrait flashed for a frame after declining a quest): the game sets the same
            // portrait again during the conversation (after a quest box). That put the plain portrait on the panel
            // and reloaded everything next frame. Same window + same portrait: keep the running animation and put
            // its current frame straight back.
            if (talkWindow == currentTalkWindow && recordId == currentRecordId && archive == currentArchive
                && activeAnimation != null && activeAnimation.panel != null && activeAnimation.loopFrames != null && activeAnimation.loopFrames.Count > 0)
            {
                Texture2D keep = activeAnimation.loopFrames[Mathf.Clamp(activeAnimation.currentFrame, 0, activeAnimation.loopFrames.Count - 1)];
                if (overrideTimer > 0f && overridePortraitFrames != null && overridePortraitFrames.Count > 0)
                    keep = overridePortraitFrames[Mathf.Clamp(overrideFrameIndex, 0, overridePortraitFrames.Count - 1) % overridePortraitFrames.Count];
                activeAnimation.panel.BackgroundTexture = keep;
                return;
            }
            CleanupWindow(talkWindow);
            if (recordId != currentRecordId || talkWindow != currentTalkWindow) ResetLookView();   // v1.7.0
            currentRecordIdForClick = recordId;
            CheckLowerModeConditions();
            
            activeAnimation = null;
            overridePortraitFrames = null;
            overrideOverlayFrames = null;
            activeOverlayPanel = null; 
            overrideTimer = 0f;
            currentReactionState = ReactionType.None;
            currentTalkWindow = talkWindow;
            currentArchive = archive;
            currentRecordId = recordId;
            hasPendingRequest = true;
        }

        void CheckLowerModeConditions()
        {
            isLowerMode = false; 
            if (GameManager.Instance.MainCamera == null) return;

            // v1.2.0: an NPC whose NPCFR record has a PortraitFocus "Lower" square uses click areas instead of
            // the camera pitch: clicking inside the square shows the Lower portrait, anywhere else the Upper one.
            UpdateClick(currentRecordIdForClick);
            if (lowerOverride.HasValue)
            {
                isLowerMode = lowerOverride.Value;
                return;
            }
            if (ClickLowerEnabled && ClickLower.HasValue)
            {
                isLowerMode = ClickLower.Value;
                return;
            }

            float npcDist = GetDistanceToNearestNPC(DistFar); 
            if (npcDist < 0) npcDist = 1.5f;

            float t = Mathf.InverseLerp(DistNear, DistFar, npcDist); 
            float requiredAngle = Mathf.Lerp(AngleNear, AngleFar, t);

            Vector3 forward = GameManager.Instance.MainCamera.transform.forward;
            if (forward.y < requiredAngle) isLowerMode = true;
        }

        // =====================================================================================================
        // DIALOGUE MOOD (v1.3.0)
        // The mood normally comes from reputation (GetReputationMoodTag). During a conversation it can also be
        // shifted by what is said: two lost reaction rolls in a row make the NPC angry, two won make them happy.
        // Other mods (Conversation Mode) can set it too through the public API below, found by reflection:
        //   DynamicPortraitsMain.MoodApiVersion (const int), SetMood(string mood, float seconds), ClearMood(),
        //   PlayReaction(string kind). mood = "Ang" | "Hap" | "" (neutral); seconds <= 0 = until the window closes.
        //   kind = "Win" | "Los" | "Grt". All reset when the talk window closes. Nothing here needs a talk
        //   window to exist; calls with no window open are ignored.
        // =====================================================================================================
        public const int MoodApiVersion = 2;   // v1.10.0: + SetRestMood, IsMoodOwned, ReputationMood, RollSerial / RollWinStreak / RollLosStreak
        public static bool ShiftFromDialogue = true;   // setting Mood > ShiftFromDialogue
        public static bool AllowExternalMood = true;   // setting Mood > AllowExternal
        const int StreakToShift = 2;

        string moodOverride;           // null = none (use reputation); "" / "_Ang" / "_Hap" otherwise
        float moodOverrideUntil;       // unscaled time, 0 = until the window closes
        int winStreak, losStreak;
        bool moodDirty;

        void LoadMoodSettings(DaggerfallWorkshop.Game.Utility.ModSupport.ModSettings.ModSettings settings, DaggerfallWorkshop.Game.Utility.ModSupport.ModSettings.ModSettingsChange change)
        {
            try { ShiftFromDialogue = settings.GetBool("Mood", "ShiftFromDialogue"); } catch { }
            try { AllowExternalMood = settings.GetBool("Mood", "AllowExternal"); } catch { }
            try { LookOn = settings.GetBool("Look", "PortraitLook"); } catch { }
            try { LookZoomMax = settings.GetFloat("Look", "LookZoomMax"); } catch { }
            try { LookZoomSwitch = settings.GetBool("Look", "LookZoomSwitch"); } catch { }
            try { FlickSpeed = settings.GetFloat("Look", "FlickSpeed"); } catch { }
            try { FlickDistance = settings.GetFloat("Look", "FlickDistance"); } catch { }
            try { LogFile.SetEnabled(settings.GetBool("Options", "OwnLogFile")); } catch { }   // 1.8.0, live
            Debug.Log("[DynamicPortraits] Mood settings: ShiftFromDialogue=" + ShiftFromDialogue + ", AllowExternal=" + AllowExternalMood);
        }

        // v1.10.0 (CM 0.87.0 face engine, user 2026-12-21 06:40 "CM owns the face"): while a mod owns the mood, DP shows that
        // mod's rest face when no override is set ("rep" = DP's reputation read, but still owned) and no longer shifts the mood
        // after two won / lost answer rolls; it only counts them (RollSerial / RollWinStreak / RollLosStreak) for the owner.
        static string externalRest;    // null = DP decides (reputation); "rep" | "" | "_Ang" | "_Hap"
        public static int RollSerial, RollWinStreak, RollLosStreak;
        public static bool IsMoodOwned { get { return externalRest != null; } }

        /// <summary>API 2: the rest face for the talk ("Ang" | "Hap" | "" neutral | "rep" = DP's reputation read, owned); null = DP decides again.</summary>
        public static void SetRestMood(string mood)
        {
            string was = externalRest;
            externalRest = mood == null ? null : mood.Trim().Equals("rep", StringComparison.OrdinalIgnoreCase) ? "rep" : NormalizeMood(mood);
            if (was != externalRest) Debug.Log("[DynamicPortraits] Rest mood " + (was ?? "(DP)") + " -> " + (externalRest ?? "(DP)") + ".");
            var dp = Instance;
            if (dp != null && dp.currentTalkWindow != null && dp.moodOverride == null && was != externalRest) dp.moodDirty = true;
        }

        /// <summary>API 2: DP's own reputation face right now ("Ang" | "Hap" | "").</summary>
        public static string ReputationMood()
        {
            var dp = Instance;
            if (dp == null) return "";
            try { string t = dp.GetReputationMoodTag(); return t == Tag_Ang ? "Ang" : t == Tag_Hap ? "Hap" : ""; } catch { return ""; }
        }

        string GetMoodTag()
        {
            if (moodOverride != null) return moodOverride;
            if (externalRest != null && externalRest != "rep") return externalRest;
            return GetReputationMoodTag();
        }

        static string NormalizeMood(string mood)
        {
            if (string.IsNullOrEmpty(mood)) return "";
            string m = mood.Trim().TrimStart('_').ToLowerInvariant();
            if (m == "ang" || m == "angry") return Tag_Ang;
            if (m == "hap" || m == "happy") return Tag_Hap;
            return "";
        }

        void ChangeMood(string newOverride, string why)
        {
            if (moodOverride == newOverride) return;
            Debug.Log("[DynamicPortraits] Mood " + (moodOverride ?? "(reputation)") + " -> " + (newOverride ?? "(reputation)") + " (" + why + ")");
            moodOverride = newOverride;
            moodDirty = true;
        }

        void ShiftMoodFromRoll(int result)
        {
            if (externalRest != null)
            {
                // v1.10.0: the owner decides; DP only counts
                if (result == 2) { RollWinStreak++; RollLosStreak = 0; }
                else if (result == 0) { RollLosStreak++; RollWinStreak = 0; }
                else return;
                RollSerial++;
                return;
            }
            if (!ShiftFromDialogue) return;
            if (result == 2) { winStreak++; losStreak = 0; }
            else if (result == 0) { losStreak++; winStreak = 0; }
            else return;

            if (losStreak >= StreakToShift && GetMoodTag() != Tag_Ang)
                ChangeMood(Tag_Ang, losStreak + " lost rolls in a row");
            else if (winStreak >= StreakToShift && GetMoodTag() != Tag_Hap)
                ChangeMood(Tag_Hap, winStreak + " won rolls in a row");
        }

        void TickMoodExpiry()
        {
            if (moodOverride != null && moodOverrideUntil > 0f && Time.unscaledTime >= moodOverrideUntil)
            {
                moodOverrideUntil = 0f;
                ChangeMood(null, "timed mood expired");
            }
        }

        void ResetMood()
        {
            if (moodOverride != null) Debug.Log("[DynamicPortraits] Mood reset (window closed).");
            moodOverride = null;
            moodOverrideUntil = 0f;
            winStreak = losStreak = 0;
            RollWinStreak = RollLosStreak = 0;
            moodDirty = false;
        }

        /// <summary>API: set the portrait mood. "Ang", "Hap" or "" (neutral); seconds &lt;= 0 = until the window closes.</summary>
        public static void SetMood(string mood, float seconds)
        {
            var dp = Instance;
            if (dp == null || !AllowExternalMood || dp.currentTalkWindow == null) return;
            string tag = NormalizeMood(mood);
            dp.moodOverrideUntil = seconds > 0f ? Time.unscaledTime + seconds : 0f;
            dp.ChangeMood(tag, "SetMood API, " + (seconds > 0f ? seconds + "s" : "whole talk"));
        }

        /// <summary>API: drop any override and go back to the reputation mood.</summary>
        public static void ClearMood()
        {
            var dp = Instance;
            if (dp == null || dp.currentTalkWindow == null) return;
            dp.moodOverrideUntil = 0f;
            dp.winStreak = dp.losStreak = 0;
            dp.ChangeMood(null, "ClearMood API");
        }

        /// <summary>API: play a reaction ("Win", "Los": portrait/sound/overlay as for a reaction roll; "Grt": the greeting). Does not change the mood.</summary>
        public static void PlayReaction(string kind)
        {
            var dp = Instance;
            if (dp == null || !AllowExternalMood || dp.currentTalkWindow == null || string.IsNullOrEmpty(kind)) return;
            string k = kind.Trim().TrimStart('_').ToLowerInvariant();
            if (k == "win") dp.OnReactionRoll(2, false);
            else if (k == "los") dp.OnReactionRoll(0, false);
            else if (k == "grt" && dp.overrideTimer <= 0f && !dp.audioSource.isPlaying) dp.InitializeWindowContent();
        }

        // =====================================================================================================
        // LOWER / UPPER API (v1.4.0)
        // Other mods (Conversation Mode's "Eyes up here") can switch the open conversation between the Lower and
        // Upper portrait. The choice holds until the talk window closes (a portrait set again later in the same
        // talk keeps it). Found by reflection: LowerApiVersion (const int), SetLower(bool), IsLower,
        // LowerSwitchCount (bumped on every switch, so callers can see that it happened).
        // DP only swaps the portrait frames; any fade or camera move belongs to the caller.
        // =====================================================================================================
        public const int LowerApiVersion = 1;
        public static int LowerSwitchCount;
        public static bool IsLower { get { return isLowerMode; } }
        bool? lowerOverride;

        /// <summary>API: show the Lower (true) or Upper (false) portrait for the rest of this conversation.</summary>
        public static void SetLower(bool lower)
        {
            var dp = Instance;
            if (dp == null || dp.currentTalkWindow == null) return;
            dp.lowerOverride = lower;
            if (isLowerMode == lower) return;
            isLowerMode = lower;
            LowerSwitchCount++;
            Debug.Log("[DynamicPortraits] Portrait switched to " + (lower ? "Lower" : "Upper") + " by API.");
            // Drop a running reaction (its frames belong to the old mode) and show the new mode now.
            if (dp.overrideTimer > 0f)
            {
                dp.overrideTimer = 0f;
                dp.CleanupTextures(true);
                dp.overridePortraitFrames = null;
                dp.overrideOverlayFrames = null;
                dp.currentReactionState = ReactionType.None;
            }
            if (dp.audioSource != null && dp.audioSource.isPlaying) dp.audioSource.Stop();
            dp.moodDirty = false;
            dp.RefreshVisuals();
        }

        // =====================================================================================================
        // LOWER POSE API (v1.11.0, CM 0.92.0 "Lower pose", user 2026-12-21 17:47/18:09)
        // The Lower portrait is a POSE, not a mood: Normal = the _Low file, Show = _Low_Hap (exposing), Cover = _Low_Ang
        // (covering up). SetLowerPose(pose) makes the Low files follow the pose instead of the mood; the Upper portrait keeps
        // following the mood. null = follow the mood as before (DP alone, or a mod that doesn't set it). Reset when the talk
        // window closes. Found by reflection: LowerPoseApiVersion (const int), SetLowerPose(string), LowerPose.
        // =====================================================================================================
        public const int LowerPoseApiVersion = 1;
        static string lowerPose;   // null | "Normal" | "Show" | "Cover"
        bool poseDirty;
        public static string LowerPose { get { return lowerPose; } }

        /// <summary>API: "Normal" | "Show" | "Cover" for the Low files of this conversation; null = follow the mood.</summary>
        public static void SetLowerPose(string pose)
        {
            string p = NormalizePose(pose);
            if (p == lowerPose) return;
            lowerPose = p;
            var dp = Instance;
            if (dp == null || dp.currentTalkWindow == null || !isLowerMode) return;
            Debug.Log("[DynamicPortraits] Lower pose " + (p ?? "follows the mood") + " (API).");
            if (dp.overrideTimer > 0f || (dp.audioSource != null && dp.audioSource.isPlaying)) { dp.poseDirty = true; return; }   // after the running greeting/reaction
            dp.moodDirty = false;
            dp.RefreshVisuals();
        }

        static string NormalizePose(string pose)
        {
            if (string.IsNullOrEmpty(pose)) return null;
            string m = pose.Trim().ToLowerInvariant();
            if (m == "show" || m == "hap" || m == "happy") return "Show";
            if (m == "cover" || m == "ang" || m == "angry") return "Cover";
            if (m == "normal" || m == "neutral") return "Normal";
            return null;
        }

        // The mood tag the Low files use: the pose's while one is set, else the mood.
        static string LowMood(string mood)
        {
            if (lowerPose == null) return mood;
            return lowerPose == "Show" ? Tag_Hap : lowerPose == "Cover" ? Tag_Ang : "";
        }
        // In Lower mode with a pose set the mood doesn't change what is shown: no reload for a mood change.
        static bool MoodIrrelevant { get { return isLowerMode && lowerPose != null; } }

        // =====================================================================================================
        // CLICK AREAS (v1.2.0)
        // Where the player clicked on the NPC's sprite when starting the conversation, and whether that was
        // inside the "Lower" square set per NPC in the Weeberfall editor (NPCFR JSON, "PortraitFocus").
        // Public so other mods (Conversation Mode) can read it; they should read it, not compute their own.
        // =====================================================================================================
        public const int ClickApiVersion = 1;
        /// <summary>Use click areas to choose Lower/Upper where a Lower square exists (else the camera-pitch rule).</summary>
        public static bool ClickLowerEnabled = true;
        /// <summary>True when the last activation ray hit the NPC's billboard plane; ClickU/ClickV are valid.</summary>
        public static bool HasClick;
        /// <summary>Click point on the billboard, 0..1: U left to right, V top to bottom.</summary>
        public static float ClickU, ClickV;
        /// <summary>Billboard height / width (to turn a square's Size, a fraction of the height, into U units).</summary>
        public static float ClickHW = 1f;
        /// <summary>Inside the Lower square (true), outside (false), or no Lower square / no click (null).</summary>
        public static bool? ClickLower;
        /// <summary>The Lower square used (centre X,Y and Size, fractions of the billboard height).</summary>
        public static bool HasLowerSquare;
        public static float LowerX, LowerY, LowerSize;

        int currentRecordIdForClick = -1;

        class ClickRecord { public int Archive = -1, Record = -1, ReplaceArchive = -1, ReplaceRecord = -1, Portrait = -1; public bool HasLower, HasUpper; public float X, Y, Size, UX, UY, USize; }
        static List<ClickRecord> clickRecords;
        static List<ClickRecord> clickRecordsCen = new List<ClickRecord>();   // 1.9.0: "PortraitFocusCen" (Weeberfall censored portraits)

        int lastFrameWithoutTalk;

        void UpdateClick(int portraitId)
        {
            // The click belongs to the activation. If the portrait is set again later in the same conversation
            // (the mouse is somewhere on the UI by then), keep the result from the start of the conversation.
            if (DaggerfallUI.Instance != null && DaggerfallUI.UIManager.TopWindow is DaggerfallTalkWindow && Time.frameCount > lastFrameWithoutTalk + 2)
            {
                Debug.Log("[DynamicPortraits] Click area: portrait set " + (Time.frameCount - lastFrameWithoutTalk) + " frames after the talk window opened; keeping the earlier click (" + (ClickLower.HasValue ? (ClickLower.Value ? "Lower" : "Upper") : "none") + ").");
                return;
            }
            // v1.4.1: same conversation still open under another window (quest offer etc.): keep the first click.
            if (currentTalkWindow != null && DaggerfallUI.Instance != null && DaggerfallUI.UIManager.ContainsWindow(currentTalkWindow))
            {
                Debug.Log("[DynamicPortraits] Click area: same conversation still open; keeping the earlier click.");
                return;
            }
            HasClick = false;
            ClickLower = null;
            HasLowerSquare = false;
            lookRec = null;
            try
            {
                Camera cam = GameManager.Instance.MainCamera;
                if (cam == null) { Debug.Log("[DynamicPortraits] Click area: no main camera."); return; }
                Ray ray = ActivationRay(cam);
                StaticNPC npc = null;
                RaycastHit hit;
                if (Physics.Raycast(ray, out hit, 10f))
                    npc = hit.transform.GetComponentInParent<StaticNPC>() ?? hit.transform.GetComponentInChildren<StaticNPC>();
                if (npc == null && TalkManager.Instance != null && TalkManager.Instance.CurrentNPCType == TalkManager.NPCType.Static)
                    npc = TalkManager.Instance.StaticNPC;
                if (npc == null) { Debug.Log("[DynamicPortraits] Click area: no static NPC under the click (mobile NPC?)."); return; }

                Renderer rend = null;
                foreach (Renderer r in npc.GetComponentsInChildren<Renderer>(true))
                    if (r is MeshRenderer) { rend = r; break; }
                if (rend == null) { Debug.Log("[DynamicPortraits] Click area: NPC has no MeshRenderer."); return; }
                Bounds b = rend.bounds;
                float w = Mathf.Sqrt(b.size.x * b.size.x + b.size.z * b.size.z);
                float h = b.size.y;
                if (w < 0.01f || h < 0.01f) { Debug.Log("[DynamicPortraits] Click area: NPC sprite has no size."); return; }

                Vector3 facing = -cam.transform.forward;
                facing.y = 0f;
                if (facing.sqrMagnitude < 1e-4f) facing = -ray.direction;
                facing.y = 0f;
                facing.Normalize();
                Vector3 right = cam.transform.right;
                right.y = 0f;
                if (right.sqrMagnitude < 1e-4f) right = Vector3.right;
                right.Normalize();
                Vector3 feet = new Vector3(b.center.x, b.min.y, b.center.z);
                float enter;
                if (!new Plane(facing, feet).Raycast(ray, out enter)) { Debug.Log("[DynamicPortraits] Click area: click ray misses the sprite plane."); return; }
                Vector3 p = ray.GetPoint(enter);
                ClickU = Vector3.Dot(p - feet, right) / w + 0.5f;
                ClickV = 1f - (p.y - feet.y) / h;
                ClickHW = h / w;
                HasClick = true;

                ClickRecord rec = FindClickRecord(npc, portraitId);
                lookRec = rec;
                if (rec != null && rec.HasLower)
                {
                    HasLowerSquare = true;
                    LowerX = rec.X; LowerY = rec.Y; LowerSize = rec.Size;
                    float halfU = rec.Size * ClickHW * 0.5f, halfV = rec.Size * 0.5f;
                    ClickLower = Mathf.Abs(ClickU - rec.X) <= halfU && Mathf.Abs(ClickV - rec.Y) <= halfV;
                }
                Debug.Log(string.Format("[DynamicPortraits] Click on NPC at u {0:0.00} v {1:0.00}: {2}.", ClickU, ClickV,
                    !ClickLower.HasValue ? "no Lower square, camera pitch decides" : ClickLower.Value ? "Lower portrait" : "Upper portrait"));
            }
            catch (Exception ex)
            {
                HasClick = false;
                ClickLower = null;
                Debug.LogWarning("[DynamicPortraits] Click area failed: " + ex.Message);
            }
        }

        // The same ray PlayerActivate fires: from the mouse cursor when it is free, else from the crosshair.
        static Ray ActivationRay(Camera cam)
        {
            try
            {
                if (GameManager.Instance.PlayerMouseLook.cursorActive)
                {
                    if (DaggerfallUnity.Settings.RetroRenderingMode > 0 && cam.targetTexture != null)
                    {
                        float largeHud = 0;
                        if (DaggerfallUI.Instance.DaggerfallHUD != null && DaggerfallUI.Instance.DaggerfallHUD.LargeHUD.Enabled && DaggerfallUnity.Settings.LargeHUDDocked)
                            largeHud = DaggerfallUI.Instance.DaggerfallHUD.LargeHUD.ScreenHeight;
                        float xm = Input.mousePosition.x / Screen.width;
                        float ym = (Input.mousePosition.y - largeHud) / (Screen.height - largeHud);
                        return cam.ScreenPointToRay(new Vector2(cam.targetTexture.width * xm, cam.targetTexture.height * ym));
                    }
                    return cam.ScreenPointToRay(Input.mousePosition);
                }
            }
            catch { }
            return new Ray(cam.transform.position, cam.transform.forward);
        }

        static ClickRecord FindClickRecord(StaticNPC npc, int portrait)
        {
            if (clickRecords == null)
                LoadClickRecords();
            if (npc == null)
                return null;
            // 1.9.0: a censored portrait uses only its own "PortraitFocusCen" squares (the normal ones don't fit it)
            bool cen = CensorBridge.IsCensoredPortrait(portrait);
            List<ClickRecord> list = cen ? clickRecordsCen : clickRecords;
            int archive = npc.Data.billboardArchiveIndex;
            int record = npc.Data.billboardRecordIndex;
            ClickRecord found = list.Count > 0 ? MatchClick(list, archive, record, portrait) : null;
            // 1.13.0 (censor step 3, Lower borrow): a censored NPC in the Mixed look that may show the REGULAR Lower art
            // (sidecar CenLowerFrom) and has no censored Lower square of its own uses the regular Lower square (the picture
            // is the regular one). Never in the global Censored look.
            if (cen && found == null && CensorBridge.LowerBorrowable(portrait))
                found = MatchClick(clickRecords, archive, record, portrait);
            return found;
        }

        static ClickRecord MatchClick(List<ClickRecord> list, int archive, int record, int portrait)
        {
            ClickRecord byTexture = null, byPortrait = null;
            foreach (ClickRecord r in list)
            {
                bool tex = (r.Archive == archive && r.Record == record) || (r.ReplaceArchive == archive && r.ReplaceRecord == record);
                bool por = portrait >= 0 && r.Portrait == portrait;
                if (tex && por) return r;
                if (tex && byTexture == null) byTexture = r;
                if (por && byPortrait == null) byPortrait = r;
            }
            return byPortrait ?? byTexture;
        }

        // NPC Flat Replacer files: loose StreamingAssets/FlatReplacements/*.json and FlatReplacements JSONs in mod bundles.
        static void LoadClickRecords()
        {
            clickRecords = new List<ClickRecord>();
            clickRecordsCen = new List<ClickRecord>();
            portraitRecords = new List<ClickRecord>();
            try
            {
                string dir = Path.Combine(Application.streamingAssetsPath, "FlatReplacements");
                if (Directory.Exists(dir))
                    foreach (string f in Directory.GetFiles(dir, "*.json"))
                        ParseClickJson(NpcSidecar.Merge(Path.GetFileName(f), File.ReadAllText(f)));   // 1.12.0 sidecar
            }
            catch (Exception ex) { Debug.LogWarning("[DynamicPortraits] Click areas, loose files: " + ex.Message); }
            try
            {
                if (ModManager.Instance != null)
                    foreach (Mod m in ModManager.Instance.GetAllMods())
                    {
                        if (m == null || !m.Enabled || m.ModInfo == null || m.ModInfo.Files == null) continue;
                        foreach (string path in m.ModInfo.Files)
                        {
                            string p = path.Replace('\\', '/');
                            if (!p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || p.IndexOf("/FlatReplacements/", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            TextAsset ta = m.GetAsset<TextAsset>(Path.GetFileName(p));
                            if (ta != null) ParseClickJson(NpcSidecar.Merge(Path.GetFileName(p), ta.text));   // 1.12.0 sidecar
                        }
                    }
            }
            catch (Exception ex) { Debug.LogWarning("[DynamicPortraits] Click areas, mod files: " + ex.Message); }
            int lower = 0;
            foreach (ClickRecord r in clickRecords) if (r.HasLower) lower++;
            Debug.Log("[DynamicPortraits] Click areas: " + lower + " NPC record(s) with a Lower square." + (NpcSidecar.Files > 0 ? " Sidecar files: " + NpcSidecar.Files + " (" + NpcSidecar.Records + " record(s))." : ""));
        }

        static void ParseClickJson(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("FlatPortrait", StringComparison.Ordinal) < 0) return;
            if (text[0] == '\uFEFF') text = text.Substring(1);
            fsData data;
            if (fsJsonParser.Parse(text, out data).Failed || data == null || !data.IsList) return;
            foreach (fsData item in data.AsList)
            {
                if (item == null || !item.IsDictionary) continue;
                var d = item.AsDictionary;
                // v1.5.0: every record's portrait (for the preload), Lower square or not
                var pr = new ClickRecord
                {
                    Archive = JsonInt(d, "TextureArchive"), Record = JsonInt(d, "TextureRecord"),
                    ReplaceArchive = JsonInt(d, "ReplaceTextureArchive"), ReplaceRecord = JsonInt(d, "ReplaceTextureRecord"),
                    Portrait = JsonInt(d, "FlatPortrait"),
                };
                if (pr.Portrait >= 0) portraitRecords.Add(pr);
                ClickRecord cen = ParseFocus(d, "PortraitFocusCen");   // 1.9.0: spots of the censored portrait
                if (cen != null && cen.HasLower) clickRecordsCen.Add(cen);
                ClickRecord rec = ParseFocus(d, "PortraitFocus");
                if (rec != null && rec.HasLower) clickRecords.Add(rec);
            }
        }

        static ClickRecord ParseFocus(Dictionary<string, fsData> d, string key)
        {
            {
                fsData focus;
                if (!d.TryGetValue(key, out focus) || focus == null || !focus.IsDictionary) return null;
                fsData lower;
                if (!focus.AsDictionary.TryGetValue("Lower", out lower) || lower == null || !lower.IsDictionary) return null;
                var ld = lower.AsDictionary;
                var rec = new ClickRecord
                {
                    Archive = JsonInt(d, "TextureArchive"),
                    Record = JsonInt(d, "TextureRecord"),
                    ReplaceArchive = JsonInt(d, "ReplaceTextureArchive"),
                    ReplaceRecord = JsonInt(d, "ReplaceTextureRecord"),
                    Portrait = JsonInt(d, "FlatPortrait"),
                    X = JsonFloat(ld, "X", 0.5f), Y = JsonFloat(ld, "Y", 0.5f), Size = JsonFloat(ld, "Size", 0f),
                };
                rec.HasLower = rec.Size > 0.0001f;
                // v1.7.0: the Upper spot too (flick direction and the zoom switch of the portrait look)
                fsData upper;
                if (focus.AsDictionary.TryGetValue("Upper", out upper) && upper != null && upper.IsDictionary)
                {
                    var ud = upper.AsDictionary;
                    rec.UX = JsonFloat(ud, "X", 0.5f); rec.UY = JsonFloat(ud, "Y", 0.5f); rec.USize = JsonFloat(ud, "Size", 0f);
                    rec.HasUpper = rec.USize > 0.0001f;
                }
                return rec;
            }
        }

        static int JsonInt(Dictionary<string, fsData> d, string key)
        {
            fsData v;
            if (!d.TryGetValue(key, out v) || v == null) return -1;
            if (v.IsInt64) return (int)v.AsInt64;
            if (v.IsDouble) return (int)v.AsDouble;
            int i;
            if (v.IsString && int.TryParse(v.AsString, out i)) return i;
            return -1;
        }

        static float JsonFloat(Dictionary<string, fsData> d, string key, float fallback)
        {
            fsData v;
            if (!d.TryGetValue(key, out v) || v == null) return fallback;
            if (v.IsDouble) return (float)v.AsDouble;
            if (v.IsInt64) return v.AsInt64;
            float f;
            if (v.IsString && float.TryParse(v.AsString, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f)) return f;
            return fallback;
        }

        float GetDistanceToNearestNPC(float maxRange)
        {
            if (GameManager.Instance.PlayerObject == null) return -1f;
            
            Vector3 playerPos = GameManager.Instance.PlayerObject.transform.position;
            Collider[] hits = Physics.OverlapSphere(playerPos, maxRange);
            float closestDist = -1f;

            foreach (Collider hit in hits)
            {
                if (hit.gameObject == GameManager.Instance.PlayerObject) continue;
                bool isNPC = (hit.GetComponent<DaggerfallEntityBehaviour>() != null);
                if (!isNPC) isNPC = (hit.GetComponentInParent<DaggerfallEntityBehaviour>() != null);
                
                if (isNPC)
                {
                    float d = Vector3.Distance(playerPos, hit.transform.position);
                    if (closestDist < 0 || d < closestDist) closestDist = d;
                }
            }
            return closestDist;
        }

        public void OnReactionRoll(int result)
        {
            OnReactionRoll(result, true);
        }

        void OnReactionRoll(int result, bool fromDialogue)
        {
            if (currentTalkWindow == null) return;

            if (fromDialogue) ShiftMoodFromRoll(result);

            // 1. Determine States
            string currentMood = GetMoodTag(); 
            string modeTag = isLowerMode ? Tag_Low : ""; 
            
            string resultTag = "";
            bool triggered = false;

            if (result == 0) // Fail
            {
                resultTag = Tag_Los;
                triggered = true;
            }
            else if (result == 2) // Success (Win)
            {
                resultTag = Tag_Win;
                triggered = true;
            }

            if (triggered)
            {
                // --- INTERRUPTION LOGIC ---
                ReactionType newReactionType = (resultTag == Tag_Win) ? ReactionType.Win : ReactionType.Los;
                
                bool isAudioPlaying = audioSource.isPlaying;
                bool isVisualActive = overrideTimer > 0;

                // 1. GREETING PROTECTION:
                // If audio is playing but we aren't in a reaction state (None), it's a greeting. 
                // User requirement: "not when it's either the greeting sound"
                if (isAudioPlaying && currentReactionState == ReactionType.None) 
                    return;

                // 2. SAME TYPE PROTECTION:
                // If we are currently playing the same reaction type (Visual or Audio), ignore to prevent "wonky" restart.
                // User requirement: "not when it's ... a sound that is the same" AND "do the same for PNGs"
                if (currentReactionState == newReactionType && isVisualActive)
                    return;

                // If we pass these checks, we are either starting fresh OR interrupting a DIFFERENT reaction type (e.g. Win -> Los).
                currentReactionState = newReactionType;

                string cif = DetermineCif(currentRecordId);
                string targetMood = GetTargetMood(currentMood, result);

                CleanupTextures(true); 
                overridePortraitFrames = new List<Texture2D>();
                overrideOverlayFrames = new List<Texture2D>();

                // --- PORTRAIT LOGIC ---
                // 1. Try Specific Reaction
                var loadWatch = System.Diagnostics.Stopwatch.StartNew();
                string lowCur = isLowerMode ? LowMood(currentMood) : currentMood, lowTarget = isLowerMode ? LowMood(targetMood) : targetMood;   // v1.11.0
                overridePortraitFrames = ScanForFrames(ConstructName(cif, currentRecordId, modeTag, lowCur, "", resultTag), SliceBudgetMs);

                // 2. Fallback to Target State
                if (overridePortraitFrames.Count == 0)
                {
                    overridePortraitFrames = ScanForFrames(ConstructName(cif, currentRecordId, modeTag, lowTarget, "", ""), SliceBudgetMs);
                }
                Debug.Log(string.Format("[DynamicPortraits] Reaction {0}: {1} frame(s) ready in {2:0.0} ms{3}.", resultTag.TrimStart('_'),
                    overridePortraitFrames.Count, loadWatch.Elapsed.TotalMilliseconds, slicing ? ", rest loading over the next frames" : ""));

                // --- INSERT THIS: CALCULATE VISUAL DURATION ---
                if (overridePortraitFrames != null)
                    currentVisualDuration = overridePortraitFrames.Count * FrameTime;
                else
                    currentVisualDuration = 0f;
                // ----------------------------------------------

                // --- OVERLAY LOGIC ---
                // [Keep your existing Overlay Logic here...]
                overrideOverlayFrames = ScanForFrames(ConstructName(cif, currentRecordId, modeTag, lowCur, Tag_Ovl, resultTag));
                if (overrideOverlayFrames.Count == 0)
                {
                    string genericName = (resultTag == Tag_Win) ? GenericWin : GenericLos;
                    overrideOverlayFrames = ScanForFrames(genericName);
                }

// --- AUDIO LOGIC ---
                bool audioPlayed = false;

                // 1. Specific Reaction (Low Angle) - e.g. "_Low_Hap_Win"
                if (isLowerMode)
                {
                    string specificLow = ConstructName(cif, currentRecordId, Tag_Low, lowCur, "", resultTag);
                    audioPlayed = AttemptPlayAudio(specificLow, true);
                }

                // 2. Specific Reaction (Standard Angle) - e.g. "_Hap_Win"
                if (!audioPlayed)
                {
                    string specificUpper = ConstructName(cif, currentRecordId, "", currentMood, "", resultTag);
                    audioPlayed = AttemptPlayAudio(specificUpper, true);
                }

                // 3. Fallback: Target Mood Sound (Low Angle) - e.g. "_Low_Hap"
                // If no specific "Win" sound exists, play the standard "Happy" sound.
                if (!audioPlayed && isLowerMode)
                {
                    string targetLow = ConstructName(cif, currentRecordId, Tag_Low, lowTarget, "", "");
                    audioPlayed = AttemptPlayAudio(targetLow, true);
                }

                // 4. Fallback: Target Mood Sound (Standard Angle) - e.g. "_Hap"
                if (!audioPlayed)
                {
                    string targetUpper = ConstructName(cif, currentRecordId, "", targetMood, "", "");
                    audioPlayed = AttemptPlayAudio(targetUpper, true);
                }

                // 5. Generic Fallback - e.g. "Ovl_Win"
                if (!audioPlayed)
                {
                    string genericSound = (resultTag == Tag_Win) ? GenericWin : GenericLos;
                    AttemptPlayAudio(genericSound, true);
                }

                // --- TIMERS (UPDATE THIS BLOCK) ---
                overrideFrameIndex = 0;
                overrideFrameTimer = 0f;
                
                float currentAudioLen = 0f;
                if (audioSource.isPlaying && audioSource.clip != null)
                    currentAudioLen = audioSource.clip.length - audioSource.time;

                // FIX: Timer is now the MAXIMUM of: Default(1.5s), Audio Remaining, or Visual Duration.
                overrideTimer = Mathf.Max(FeedbackDuration, currentAudioLen, currentVisualDuration);

                RefreshVisuals();
            }
        }

        string GetTargetMood(string current, int result)
        {
            if (result == 2) // Win
            {
                if (current == Tag_Ang) return ""; 
                return Tag_Hap; 
            }
            if (result == 0) // Los
            {
                if (current == Tag_Hap) return ""; 
                return Tag_Ang; 
            }
            return current;
        }
        
        string ConstructName(string cif, int id, string mode, string mood, string ovl, string result)
        {
            return $"{cif}_{id}{mode}{mood}{ovl}{result}";
        }

void InitializeWindowContent()
        {
            // Check if the UI is fully built. If not, return and try again next frame.
            if (currentTalkWindow.NativePanel == null || FindPortraitPanel(currentTalkWindow.NativePanel) == null) 
                return;

            // v1.7.2 (audit): one line per talk, so a hang while the portrait loads shows up as the last DP line
            Debug.Log("[DynamicPortraits] Talk portrait " + currentRecordId + ": loading (mood '" + GetMoodTag() + "', Lower " + isLowerMode + ", " + inFlight.Count + " preload request(s) in flight).");
            RefreshVisuals();
            
            string usedCif = DetermineCif(currentRecordId);
            string mood = GetMoodTag();
            string lowMood = LowMood(mood);   // v1.11.0: the Low files follow the pose
            
            // 1. Audio Priority List
            // We search for Greeting-specific sounds first, then fall back to Standard sounds.
            var candidates = new List<string>();

            // --- A. GREETING SOUNDS (Highest Priority) ---
            if (isLowerMode)
            {
                // 1. Low + Mood + Grt (e.g. "_Low_Hap_Grt")
                candidates.Add(ConstructName(usedCif, currentRecordId, Tag_Low, lowMood, "", Tag_Grt));
                // 2. Low + Grt (e.g. "_Low_Grt")
                candidates.Add(ConstructName(usedCif, currentRecordId, Tag_Low, "", "", Tag_Grt));
            }
            // 3. Mood + Grt (e.g. "_Hap_Grt")
            candidates.Add(ConstructName(usedCif, currentRecordId, "", mood, "", Tag_Grt));
            // 4. Base + Grt (e.g. "_Grt")
            candidates.Add(ConstructName(usedCif, currentRecordId, "", "", "", Tag_Grt));

            // --- B. STANDARD SOUNDS (Fallback) ---
            if (isLowerMode)
            {
                candidates.Add(ConstructName(usedCif, currentRecordId, Tag_Low, lowMood, "", ""));
                candidates.Add(ConstructName(usedCif, currentRecordId, Tag_Low, "", "", ""));
            }
            candidates.Add(ConstructName(usedCif, currentRecordId, "", mood, "", ""));
            candidates.Add(ConstructName(usedCif, currentRecordId, "", "", "", ""));

            string playedName = null;

            // 2. Play Audio
            foreach (string candidate in candidates)
            {
                if (AttemptPlayAudio(candidate, true))
                {
                    playedName = candidate;
                    break;
                }
            }

            // 3. Greeting Animation Logic
            List<Texture2D> greetingFrames = new List<Texture2D>();
            string finalVisualName = "";

            // A. Try the "Ideal" specific visual first (Runs even if NO audio found)
            string idealVisualName = ConstructName(usedCif, currentRecordId, isLowerMode ? Tag_Low : "", isLowerMode ? lowMood : mood, "", Tag_Grt);
            greetingFrames = ScanForFrames(idealVisualName, SliceBudgetMs);   // v1.7.2 (audit): no unbudgeted load at talk open
            
            if (greetingFrames.Count > 0)
            {
                finalVisualName = idealVisualName;
            }
            // B. If Ideal not found AND we have audio, try fallback to audio name
            else if (!string.IsNullOrEmpty(playedName))
            {
                bool contextMismatch = false;
                if (isLowerMode && !playedName.Contains(Tag_Low)) contextMismatch = true;
                string wantMood = isLowerMode && playedName.Contains(Tag_Low) ? lowMood : mood;   // v1.11.0
                if (!string.IsNullOrEmpty(wantMood) && !playedName.Contains(wantMood)) contextMismatch = true;

                if (!contextMismatch)
                {
                    // FIX: If the audio already has _Grt (e.g. "_Hap_Grt.wav"), 
                    // we must NOT append it again, or we'd look for "_Hap_Grt_Grt".
                    if (playedName.EndsWith(Tag_Grt))
                        finalVisualName = playedName;
                    else
                        finalVisualName = playedName + Tag_Grt;

                    greetingFrames = ScanForFrames(finalVisualName, SliceBudgetMs);
                }
            }

            // 4. Apply Visuals if found
            if (greetingFrames.Count > 0)
            {
                CleanupTextures(true);
                overridePortraitFrames = greetingFrames;
                
                // Look for matching overlay (e.g. _Low_Hap_Ovl_Grt)
                string baseName = finalVisualName.Substring(0, finalVisualName.LastIndexOf(Tag_Grt));
                string overlayName = baseName + Tag_Ovl + Tag_Grt;
                overrideOverlayFrames = ScanForFrames(overlayName);

                // --- TIMER LOGIC ---
                // Calculate visual duration (Frames * 0.2s)
                float visualDuration = overridePortraitFrames.Count * FrameTime;
                currentVisualDuration = visualDuration;

                if (audioSource.isPlaying && audioSource.clip != null)
                {
                    // If audio is playing, use the longer of the two.
                    overrideTimer = Mathf.Max(audioSource.clip.length, visualDuration);
                }
                else
                {
                    // If NO audio, play for visual length.
                    overrideTimer = Mathf.Max(FeedbackDuration, visualDuration);
                }

                overrideFrameIndex = 0;
                overrideFrameTimer = 0f;
                
                RefreshVisuals();
            }

            hasPendingRequest = false;
        }

        void RefreshVisuals()
        {
            if (currentTalkWindow == null) return;
            Panel rootPanel = currentTalkWindow.NativePanel;
            if (rootPanel == null) return;
            Panel portraitPanel = FindPortraitPanel(rootPanel);
            if (portraitPanel == null) return;

            string moodTag = GetMoodTag();
            
            if (activeLoadCoroutine != null) StopCoroutine(activeLoadCoroutine);
            loadGen++;
            activeLoadCoroutine = StartCoroutine(LoadPortraitRoutine(portraitPanel, currentRecordId, moodTag));

            ManageOverlayPanel(portraitPanel);
        }

        void ManageOverlayPanel(Panel portraitPanel)
        {
            if (activeOverlayPanel != null && activeOverlayPanel.Parent != null)
            {
                if (activeOverlayPanel.Parent is Panel parentPanel)
                    parentPanel.Components.Remove(activeOverlayPanel);
            }
            activeOverlayPanel = null;

            if (overrideTimer > 0 && overrideOverlayFrames != null && overrideOverlayFrames.Count > 0)
            {
                activeOverlayPanel = new Panel();
                activeOverlayPanel.Tag = OverlayTag;
                activeOverlayPanel.Position = Vector2.zero;
                activeOverlayPanel.Size = portraitPanel.Size;
                activeOverlayPanel.BackgroundTexture = overrideOverlayFrames[0];
                activeOverlayPanel.BackgroundTextureLayout = BackgroundLayout.StretchToFill;
                portraitPanel.Components.Add(activeOverlayPanel);
            }
        }

        // 1.8.0 stale-load guard (SSF Reverberated idea): every load takes a ticket; a newer load, a closed window or
        // another NPC makes the old one stop at its next frame instead of writing into the new portrait.
        int loadGen, audioGen;
        bool LoadStillValid(int gen, int recordId, Panel targetPanel, PortraitAnimation anim)
        {
            return gen == loadGen && currentTalkWindow != null && currentRecordId == recordId
                && activeAnimation == anim && anim != null && anim.panel == targetPanel;
        }

        IEnumerator LoadPortraitRoutine(Panel targetPanel, int recordId, string moodTag)
        {
            int gen = loadGen;
            string usedCif = null;
            string usedSuffix = ""; 
            Texture2D frameZero = null;

var strategies = new List<string>();
            if (isLowerMode)
            {
                // 1. Try Low variations first
                strategies.Add(Tag_Low + LowMood(moodTag));   // v1.11.0: the pose while one is set
                strategies.Add(Tag_Low);
                
                // 2. Fallback: If Low doesn't exist, try Standard (Upper) variations
                // This ensures the animation still plays (using the Upper sprites) 
                // even if the specific "_Low" files are missing.
                strategies.Add(moodTag);
                strategies.Add("");     
            }
            else
            {
                strategies.Add(moodTag);           
                strategies.Add("");                
            }

            foreach (var suffix in strategies)
            {
                foreach (string cif in PortraitCifCandidates)
                {
                    frameZero = TryLoadSingleFrame(cif, recordId, suffix, 0);
                    if (frameZero != null)
                    {
                        usedCif = cif;
                        usedSuffix = suffix;
                        break;
                    }
                }
                if (frameZero != null) break;
            }

            if (frameZero == null) yield break; 

            targetPanel.BackgroundTexture = frameZero;
            var newLoop = new List<Texture2D>();
            newLoop.Add(frameZero);

            activeAnimation = new PortraitAnimation 
            { 
                panel = targetPanel, 
                loopFrames = newLoop, 
                currentFrame = 0, 
                timer = 0f 
            };

            // v1.5.0: frames already in the cache (preloaded) are added at once, so the loop never plays while it is
            // still growing (that wrapped early: 0,1,0,1,2,... = flicker when a portrait or mood came up).
            PortraitAnimation anim = activeAnimation;
            if (!InCache($"{usedCif}_{recordId}{usedSuffix}-1"))
            {
                yield return null;
                if (!LoadStillValid(gen, recordId, targetPanel, anim)) yield break;
            }

            for (int f = 1; f < MaxFramesPerPortrait; f++)
            {
                bool cached = InCache($"{usedCif}_{recordId}{usedSuffix}-{f}");
                Texture2D tex = TryLoadSingleFrame(usedCif, recordId, usedSuffix, f);
                if (tex == null) break; 
                if (anim.loopFrames != null) anim.loopFrames.Add(tex);
                if (!cached)
                {
                    yield return null;
                    if (!LoadStillValid(gen, recordId, targetPanel, anim)) yield break;
                }
            }

            LoadLoopConfig(usedCif, recordId, usedSuffix, anim.loopFrames);
            if (gen == loadGen) activeLoadCoroutine = null;
        }

        Texture2D TryLoadSingleFrame(string cifName, int record, string suffix, int frame)
        {
            // v1.5.0: one cached path for Upper and custom frames (same names as TextureReplacement's CifRci).
            return GetFrame($"{cifName}_{record}{suffix}-{frame}");
        }

        bool AttemptPlayAudio(string fileNameNoExt, bool isReaction)
        {
            // PRIORITY FIX: Check Disk (Loose File) First
            string path = Path.Combine(Application.streamingAssetsPath, "Sound", "PortraitSounds", fileNameNoExt + ".wav");
            if (File.Exists(path))
            {
                StartCoroutine(LoadAndPlayAudioDisk(path, isReaction, ++audioGen));
                return true;
            }

            // Check Mod System Second
            if (ModManager.Instance != null)
            {
                if (ModManager.Instance.TryGetAsset<AudioClip>(fileNameNoExt, false, out AudioClip packedClip))
                {
                    PlayClip(packedClip, isReaction);
                    return true;
                }
            }

            return false;
        }

        void PlayClip(AudioClip clip, bool isReaction)
        {
             if (clip != null && audioSource != null)
            {
                audioSource.Stop(); // Ensure any existing audio stops (Interrupt)
                audioSource.clip = clip;
                audioSource.loop = false; 
                audioSource.Play();

                if (isReaction)
                    overrideTimer = Mathf.Max(clip.length, currentVisualDuration);
            }
        }

 
        IEnumerator LoadAndPlayAudioDisk(string path, bool isReaction, int gen)
        {
            string url = "file://" + path.Replace("\\", "/");
            using (UnityWebRequest www = UnityWebRequestMultimedia.GetAudioClip(url, AudioType.WAV))
            {
                yield return www.SendWebRequest();
                if (www.isNetworkError || www.isHttpError) yield break;
                // 1.8.0 stale-load guard: a newer sound or a closed window wins; this one is dropped
                if (gen != audioGen || currentTalkWindow == null) yield break;
                
                AudioClip clip = DownloadHandlerAudioClip.GetContent(www);
                PlayClip(clip, isReaction);
            }
        }

        // v1.4.1: reaction frames load within a time budget per frame; the rest arrive over the next frames
        // (appended to the same list, reaction timer extended), so a long loop no longer freezes the game.
        const double SliceBudgetMs = 6.0;
        bool slicing;

        Texture2D LoadFrameByName(string texName) { return GetFrame(texName); }

        // =====================================================================================================
        // FRAME CACHE + PRELOAD (v1.5.0, user: stutter when a conversation opens / a mood or reaction starts)
        // Every portrait frame ("{cif}_{record}{suffix}-{frame}") goes through GetFrame: loaded once, then kept for
        // the session (misses too). Before, Upper frames came through TextureReplacement.TryImportCifRci, which
        // loads from the mod bundle WITHOUT DFU's asset cache, on every open, mood change and reaction (and
        // DetermineCif loaded frame 0 of every candidate each time). Loose PNGs were read and decoded each time.
        // After a transition or a game load the portraits of the NPCs around the player are loaded in the
        // background (bundle: async, loose PNG: one per frame), nearest first, so the first conversation and
        // the first Lower/mood switch find them ready.
        // =====================================================================================================
        const string CachedTexTag = "DynamicPortrait_Cached";
        static readonly Dictionary<string, Texture2D> frameCache = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> frameMiss = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly List<Texture2D> ownedCache = new List<Texture2D>();
        static readonly Dictionary<int, string> cifByRecord = new Dictionary<int, string>();
        public static bool PreloadEnabled = true;
        public const float PreloadRadius = 30f;
        public const int PreloadMaxNpcs = 24;
        static readonly string[] PreloadSuffixes = { "", "_Low", "_Hap", "_Ang", "_Low_Hap", "_Low_Ang" };

        // v1.7.2 (audit): bundle frames the preload is still loading in the background. A synchronous load of the same
        // asset meanwhile can stall Unity (suspected tester freeze on refused NPCs, whose _Ang frames preload last).
        static readonly HashSet<string> inFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int MaxInFlight = 8;

        Texture2D GetFrame(string texName)
        {
            // 1.12.0 (censor Mixed look, step 1 proof): during a talk with an NPC who shows its censored version, that
            // NPC's portrait frames go by their censored names ("..._Cen-N", or missing). The cache keys differ, so the
            // same replacer's uncensored neighbour keeps the normal frames. Unchanged without Weeberfall's censor 1.1.0.
            texName = CensorBridge.TalkName(texName);
            if (texName == null) return null;
            if (inFlight.Contains(texName)) return null;   // not cached as a miss: the preload will store it
            Texture2D t;
            if (frameCache.TryGetValue(texName, out t))
            {
                if (t != null) return t;
                frameCache.Remove(texName);
            }
            if (frameMiss.Contains(texName)) return null;
            t = LoadFrameRaw(texName);
            if (t == null) { frameMiss.Add(texName); return null; }
            StoreFrame(texName, t);
            return t;
        }

        static bool InCache(string texName) { Texture2D t; return (frameCache.TryGetValue(texName, out t) && t != null) || frameMiss.Contains(texName); }

        static void StoreFrame(string texName, Texture2D t)
        {
            if (t.name == CustomTexTag) { t.name = CachedTexTag; ownedCache.Add(t); }   // ours: never destroyed by CleanupTextures
            t.filterMode = FilterMode.Point;
            frameCache[texName] = t;
            frameNames[t] = texName;
        }

        // v1.6.0 API (Conversation Mode lip sync): the file name (without .png) of a frame Dynamic Portraits shows,
        // e.g. "TFAC00I0.RCI_6903600_Low_Hap-3", or null for a texture DP did not load.
        static readonly Dictionary<Texture, string> frameNames = new Dictionary<Texture, string>();
        public static string FrameName(Texture tex)
        {
            string n;
            return tex != null && frameNames.TryGetValue(tex, out n) ? n : null;
        }

        Texture2D LoadFrameRaw(string texName)
        {
            texName = CensorBridge.Physical(texName);   // 1.9.0: Weeberfall censored look ("_Cen" file, or null = missing)
            if (texName == null) return null;
            string path = Path.Combine(Application.streamingAssetsPath, "Textures", "CifRci", texName + ".png");
            if (File.Exists(path)) return LoadTexture(path);
            if (ModManager.Instance != null && ModManager.Instance.TryGetAsset<Texture2D>(texName, false, out Texture2D modTex)) return modTex;
            return null;
        }

        // 1.9.0: Weeberfall's Censored setting switched: every cached frame and miss belongs to the other look.
        int censorGen = -1;
        void TickCensor()
        {
            int g = CensorBridge.Generation;
            if (g == censorGen) return;
            if (censorGen < 0) { censorGen = g; return; }
            if (currentTalkWindow != null) return;   // after the conversation
            censorGen = g;
            foreach (Texture2D t in ownedCache) if (t != null) Destroy(t);
            ownedCache.Clear();
            frameCache.Clear();
            frameNames.Clear();
            frameMiss.Clear();
            cifByRecord.Clear();
            loopConfigs.Clear();   // 1.11.1
            Debug.Log("[DynamicPortraits] Weeberfall look switched (" + (CensorBridge.On ? "censored" : "uncensored") + "): portrait frames will load again.");
            SchedulePreload("look switched");
        }

        // A new place: drop the old portraits (loose-file textures are ours to destroy; bundle assets belong to DFU's
        // cache), never while a conversation is open.
        void ClearFrameCache()
        {
            if (currentTalkWindow != null) return;
            foreach (Texture2D t in ownedCache) if (t != null) Destroy(t);
            ownedCache.Clear();
            frameCache.Clear();
            frameNames.Clear();
            loopConfigs.Clear();   // 1.11.1
        }

        float preloadAt = -1f;
        bool preloadHooked, preloadRunning;
        string preloadWhy;

        int preloadGen;   // 1.8.0 stale-load guard: a newer transition stops a running preload at its next safe point
        void SchedulePreload(string why)
        {
            preloadGen++;
            HarmonyLoader.Guard.CheckSoon(1f);   // 1.8.0: another mod may patch on load
            if (!PreloadEnabled) return;
            preloadAt = Time.realtimeSinceStartup + 2.5f;
            preloadWhy = why;
        }

        void TickPreload()
        {
            if (!preloadHooked)
            {
                preloadHooked = true;
                PlayerEnterExit.OnTransitionInterior += e => SchedulePreload("entered a building");
                PlayerEnterExit.OnTransitionExterior += e => SchedulePreload("went outside");
                PlayerEnterExit.OnTransitionDungeonInterior += e => SchedulePreload("entered a dungeon");
                PlayerEnterExit.OnTransitionDungeonExterior += e => SchedulePreload("left a dungeon");
                DaggerfallWorkshop.Game.Serialization.SaveLoadManager.OnLoad += sd => SchedulePreload("game loaded");
                SchedulePreload("mod started");
            }
            if (preloadRunning && Time.realtimeSinceStartup - preloadStartedAt > 120f)
            {
                preloadRunning = false;   // v1.7.2 (audit): an exception inside the routine left it stuck for the session
                inFlight.Clear();
                Debug.Log("[DynamicPortraits] Preload: previous run never finished; allowed again.");
            }
            if (preloadAt < 0f || preloadRunning || Time.realtimeSinceStartup < preloadAt) return;
            if (GameManager.Instance == null || !GameManager.Instance.IsPlayingGame() || DaggerfallUI.Instance == null
                || !(DaggerfallUI.UIManager.TopWindow is DaggerfallHUD))
                return;
            preloadAt = -1f;
            ClearFrameCache();
            StartCoroutine(PreloadRoutine(preloadWhy));
        }

        float preloadStartedAt;
        void PreloadStopped(string why)
        {
            preloadRunning = false;
            Debug.Log("[DynamicPortraits] Preload (" + why + ") stopped: a newer transition came first.");
        }

        IEnumerator PreloadRoutine(string why)
        {
            preloadRunning = true;
            int gen = preloadGen;
            preloadStartedAt = Time.realtimeSinceStartup;
            var total = System.Diagnostics.Stopwatch.StartNew();
            double mainMs = 0, worstMs = 0;
            int npcs = 0, frames = 0;
            var sw = new System.Diagnostics.Stopwatch();
            if (clickRecords == null) LoadClickRecords();
            yield return null;

            Vector3 me = GameManager.Instance.PlayerObject != null ? GameManager.Instance.PlayerObject.transform.position : Vector3.zero;
            var list = new List<KeyValuePair<float, int>>();
            var seen = new HashSet<long>();
            foreach (StaticNPC npc in FindObjectsOfType<StaticNPC>())
            {
                if (npc == null) continue;
                float d = (npc.transform.position - me).sqrMagnitude;
                if (d > PreloadRadius * PreloadRadius) continue;
                int portrait = PortraitFor(npc);
                if (portrait < 0) continue;
                // 1.13.0 (user "please also fix this", 2026-12-23): an NPC that shows its censored version in the Mixed look
                // preloads its censored frames, under the names GetFrame asks for during the talk (the same portrait
                // can be preloaded twice: once censored, once not).
                bool cen = CensorBridge.MixedCensoredNpc(npc.gameObject);
                if (!seen.Add(portrait * 2L + (cen ? 1 : 0))) continue;
                list.Add(new KeyValuePair<float, int>(cen ? -d - 1f : d, portrait));   // a negative key marks the censored entry
            }
            list.Sort((a, b) => Mathf.Abs(a.Key).CompareTo(Mathf.Abs(b.Key)));
            if (list.Count > PreloadMaxNpcs) list.RemoveRange(PreloadMaxNpcs, list.Count - PreloadMaxNpcs);

            // v1.5.1: two passes, so every nearby NPC's first conversation is covered before any mood art:
            // pass 1 = Upper + Lower loops, pass 2 = the mood loops. Bundle frames are requested together
            // (all frames of a loop at once, loaded on Unity's loading thread); loose PNGs one per frame.
            var cifs = new Dictionary<int, string>();
            foreach (var entry in list)
            {
                if (gen != preloadGen) { PreloadStopped(why); yield break; }
                int rec = entry.Value;
                string cif;
                if (!cifByRecord.TryGetValue(rec, out cif))
                {
                    cif = null;
                    foreach (string c in PortraitCifCandidates)
                    {
                        if (FrameSource(c + "_" + rec + "-0") != 0) { cif = c; break; }
                    }
                    if (cif == null)
                        foreach (string c in PortraitCifCandidates)
                        {
                            // vanilla CIF/RCI faces (no replacement file): found through TextureReplacement only
                            while (currentTalkWindow != null) yield return null;
                            bool has = GetFrame(c + "_" + rec + "-0") != null;
                            yield return null;
                            if (has) { cif = c; break; }
                        }
                    cifByRecord[rec] = cif;
                }
                if (cif != null) { cifs[rec] = cif; npcs++; }
            }
            string[][] passes = { new[] { "", "_Low" }, new[] { "_Hap", "_Ang", "_Low_Hap", "_Low_Ang" } };
            int pass1Frames = 0;
            double pass1Secs = 0;
            for (int pass = 0; pass < passes.Length; pass++)
            {
                foreach (var entry in list)
                {
                    string cif;
                    if (!cifs.TryGetValue(entry.Value, out cif)) continue;
                    foreach (string suffix in passes[pass])
                    {
                        // safe point: no request of this routine is in flight here
                        if (gen != preloadGen) { PreloadStopped(why); yield break; }
                        var requests = new List<KeyValuePair<string, AssetBundleRequest>>();
                        for (int f = 0; f < MaxFramesPerPortrait; f++)
                        {
                            string name = cif + "_" + entry.Value + suffix + "-" + f;
                            if (entry.Key < 0f)
                            {
                                name = CensorBridge.MixedCensoredName(name);   // 1.13.0: the censored version's name
                                if (name == null) break;   // missing for the censored version (ends the chain, as in the talk)
                            }
                            if (InCache(name)) { if (frameMiss.Contains(name)) break; continue; }
                            Mod owner;
                            string phys;
                            int src = FrameSource(name, out owner, out phys);
                            if (src == 0) { frameMiss.Add(name); break; }
                            while (currentTalkWindow != null) yield return null;   // never compete with an open conversation
                            if (src == 2)
                            {
                                requests.Add(new KeyValuePair<string, AssetBundleRequest>(name, owner.AssetBundle.LoadAssetAsync<Texture2D>(phys)));
                                inFlight.Add(name);
                                // v1.7.2 (audit): at most 8 bundle loads in flight; a talk opened meanwhile must never
                                // load the same asset synchronously while it is still loading in the background.
                                if (requests.Count >= MaxInFlight)
                                {
                                    foreach (var kv in requests)
                                    {
                                        if (!kv.Value.isDone) yield return kv.Value;
                                        inFlight.Remove(kv.Key);
                                        Texture2D t = kv.Value.asset as Texture2D;
                                        if (t != null) { if (!InCache(kv.Key)) StoreFrame(kv.Key, t); frames++; } else frameMiss.Add(kv.Key);
                                    }
                                    requests.Clear();
                                }
                            }
                            else
                            {
                                sw.Reset(); sw.Start();
                                if (GetFrame(name) != null) frames++;
                                double ms = sw.Elapsed.TotalMilliseconds; mainMs += ms; worstMs = Math.Max(worstMs, ms);
                                yield return null;
                            }
                        }
                        foreach (var kv in requests)
                        {
                            if (!kv.Value.isDone) yield return kv.Value;
                            inFlight.Remove(kv.Key);
                            Texture2D t = kv.Value.asset as Texture2D;
                            if (t != null) { if (!InCache(kv.Key)) StoreFrame(kv.Key, t); frames++; } else frameMiss.Add(kv.Key);
                        }
                        yield return null;
                    }
                }
                if (pass == 0) { pass1Frames = frames; pass1Secs = total.Elapsed.TotalSeconds; }
            }
            Debug.Log(string.Format("[DynamicPortraits] Preload ({0}): Upper + Lower of {1} NPC(s) ready after {2:0.0} s ({3} frames).", why, npcs, pass1Secs, pass1Frames));
            Debug.Log(string.Format("[DynamicPortraits] Preload ({0}): {1} NPC portrait(s), {2} frame(s) in {3:0.0} s; main-thread load time {4:0.0} ms (worst frame {5:0.0} ms).",
                why, npcs, frames, total.Elapsed.TotalSeconds, mainMs, worstMs));
            preloadRunning = false;
        }

        // Where a frame lives without loading it: 1 loose PNG, 2 a mod bundle (owner), 0 nowhere found.
        static int FrameSource(string name) { Mod m; string p; return FrameSource(name, out m, out p); }
        // 1.9.0: phys = the file actually loaded (Weeberfall's censored "_Cen" name while censored), null when missing.
        static int FrameSource(string name, out Mod owner, out string phys)
        {
            owner = null;
            phys = name = CensorBridge.Physical(name);
            if (name == null) return 0;
            if (File.Exists(Path.Combine(Application.streamingAssetsPath, "Textures", "CifRci", name + ".png"))) return 1;
            if (ModManager.Instance != null)
                foreach (Mod m in ModManager.Instance.EnumerateModsReverse())
                    if (m.Enabled && m.AssetBundle != null && m.AssetBundle.Contains(name)) { owner = m; return 2; }
            return 0;
        }

        // The portrait an NPC will show: its NPC Flat Replacer record's FlatPortrait (else -1).
        static int PortraitFor(StaticNPC npc)
        {
            if (portraitRecords == null || npc == null) return -1;
            int archive = npc.Data.billboardArchiveIndex, record = npc.Data.billboardRecordIndex;
            foreach (ClickRecord r in portraitRecords)
                if (r.Portrait >= 0 && ((r.Archive == archive && r.Record == record) || (r.ReplaceArchive == archive && r.ReplaceRecord == record)))
                    return r.Portrait;
            return -1;
        }
        static List<ClickRecord> portraitRecords;

        List<Texture2D> ScanForFrames(string name) { return ScanForFrames(name, 0.0); }

        List<Texture2D> ScanForFrames(string name, double budgetMs)
        {
            slicing = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var frames = new List<Texture2D>();
            int frameIndex = 0;
            
            while (frameIndex < 512)   // v1.6.1: hard cap, never spin forever on a bad frame source
            {
                if (budgetMs > 0.0 && frames.Count > 0 && sw.Elapsed.TotalMilliseconds > budgetMs)
                {
                    slicing = true;
                    StartCoroutine(ContinueFrames(name, frames, frameIndex, budgetMs));
                    return frames;
                }
                string texName = $"{name}-{frameIndex}";
                Texture2D tex = null;
                
                tex = GetFrame(texName);   // v1.5.0: cached (loose file first, then mods)

                if (tex != null) { frames.Add(tex); frameIndex++; }
                else break;
            }
            
            if (frames.Count == 0)
            {
                 Texture2D single = GetFrame(name);
                 if (single != null) frames.Add(single);
            }
            return frames;
        }

        IEnumerator ContinueFrames(string name, List<Texture2D> frames, int frameIndex, double budgetMs)
        {
            var sw = new System.Diagnostics.Stopwatch();
            int added = 0;
            while (frameIndex < 512)
            {
                yield return null;
                sw.Reset(); sw.Start();
                while (sw.Elapsed.TotalMilliseconds < budgetMs && frameIndex < 512)
                {
                    if (!ReferenceEquals(frames, overridePortraitFrames) || overrideTimer <= 0f)
                    {
                        Debug.Log("[DynamicPortraits] Reaction frames for '" + name + "': reaction ended, stopped at frame " + frameIndex + ".");
                        yield break;   // reaction replaced or over; its list was already cleaned up
                    }
                    Texture2D tex = LoadFrameByName(name + "-" + frameIndex);
                    if (tex == null)
                    {
                        Debug.Log("[DynamicPortraits] Reaction frames for '" + name + "': " + frames.Count + " total (" + added + " loaded in the background).");
                        yield break;
                    }
                    frames.Add(tex);
                    frameIndex++;
                    added++;
                    currentVisualDuration += FrameTime;
                    overrideTimer = Mathf.Max(overrideTimer, (frames.Count - overrideFrameIndex) * FrameTime);
                }
            }
        }

        Texture2D LoadTexture(string path)
        {
            byte[] fileData;
            try { fileData = File.ReadAllBytes(path); }
            catch (Exception e) { Debug.LogWarning("[DynamicPortraits] Could not read " + path + ": " + e.Message); return null; }
            // v1.7.2 (audit): no mipmaps (point-filtered portraits never use them; saves a third of the memory);
            // a file that is not a valid image is not cached as a frame.
            Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(fileData)) { Destroy(tex); return null; }
            tex.filterMode = FilterMode.Point;
            tex.name = CustomTexTag; 
            return tex;
        }

        static FieldInfo reactionField;
        static bool reactionFieldLooked;

        string GetReputationMoodTag()
        {
            int effectiveReaction = 0;
            
            if (TalkManager.Instance != null)
            {
                try 
                {
                    if (!reactionFieldLooked) { reactionFieldLooked = true; reactionField = typeof(TalkManager).GetField("reactionToPlayer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public); }   // 1.11.1 perf: looked up once
                    FieldInfo field = reactionField;
                    if (field != null) effectiveReaction = (int)field.GetValue(TalkManager.Instance);
                }
                catch {}
            }

            // FORCE SCAN: Always check Global Faction standing for Static NPCs, 
			// ensuring Guild/Temple reputation takes priority over local modifiers.
			if (TalkManager.Instance != null && TalkManager.Instance.StaticNPC != null)
            {
                StaticNPC npc = TalkManager.Instance.StaticNPC;
                int currentFactionID = npc.Data.factionID;

                // v1.6.1: guarded (a mod faction whose parent chain loops would hang the game here)
                for (int guard = 0; currentFactionID != 0 && guard < 32; guard++)
                {
                    FactionFile.FactionData currentData = GetFactionDataSafely(currentFactionID);
                    if (currentData.id == 0) break; 

                    if (currentData.rep <= AngryThreshold)
                    {
                        effectiveReaction = currentData.rep;
                        break; 
                    }
                    if (currentData.rep >= HappyThreshold)
                    {
                        effectiveReaction = currentData.rep;
                        break; 
                    }

                    currentFactionID = currentData.parent;
                }
            }

            if (effectiveReaction <= AngryThreshold) return Tag_Ang;
            if (effectiveReaction >= HappyThreshold) return Tag_Hap;
            return ""; 
        }

        FactionFile.FactionData GetFactionDataSafely(int id)
        {
             FactionFile.FactionData data = new FactionFile.FactionData();
             if (GameManager.Instance.PlayerEntity != null)
                 GameManager.Instance.PlayerEntity.FactionData.GetFactionData(id, out data);
             return data;
        }

        string DetermineCif(int recordId)
        {
            string found;
            if (cifByRecord.TryGetValue(recordId, out found)) return found;
            foreach (string cif in PortraitCifCandidates)
                if (GetFrame(cif + "_" + recordId + "-0") != null) { cifByRecord[recordId] = cif; return cif; }
            cifByRecord[recordId] = null;
            return null;
        }

        static readonly Dictionary<string, FrameLoopConfig> loopConfigs = new Dictionary<string, FrameLoopConfig>(StringComparer.OrdinalIgnoreCase);

        void LoadLoopConfig(string usedCif, int recordId, string moodSuffix, List<Texture2D> allFrames)
        {
            if (string.IsNullOrEmpty(usedCif) || allFrames == null) return;
            string configName = usedCif + "_" + recordId + moodSuffix + "-0.json"; 
            // 1.11.1 perf: a portrait's loop config is looked for on disk once per place (kept with the frame cache, which
            // also remembers missing frames), not on every portrait load / mood change.
            FrameLoopConfig parsed;
            if (!loopConfigs.TryGetValue(configName, out parsed))
            {
                parsed = null;
                string configPath = Path.Combine(Application.streamingAssetsPath, "Textures/CifRci", configName);
                if (File.Exists(configPath))
                {
                    try { parsed = JsonUtility.FromJson<FrameLoopConfig>(File.ReadAllText(configPath)); } catch { parsed = null; }
                }
                loopConfigs[configName] = parsed;
            }
            if (parsed != null)
            {
                try {
                    if (parsed != null && parsed.loopFrames != null && parsed.loopFrames.Length > 0) {
                        var newLoop = new List<Texture2D>();
                        foreach (int index in parsed.loopFrames)
                            if (index >= 0 && index < allFrames.Count) newLoop.Add(allFrames[index]);
                        if (activeAnimation != null) activeAnimation.loopFrames = newLoop;
                    }
                } catch { }
            }
        }

        Panel FindPortraitPanel(Panel root)
        {
            Panel best = null;
            float bestScore = 0f;
            float rootW = root.Size.x;
            float rootH = root.Size.y;
            void Scan(Panel p) {
                if (p.Tag != null && p.Tag.Equals(OverlayTag)) return;
                if (p.BackgroundTexture != null && p != root) {
                    float w = p.Size.x, h = p.Size.y, area = w * h;
                    if (w >= 40f && w <= 120f && h >= 60f && h <= 140f) {
                        float aspect = w / Mathf.Max(h, 1f);
                        if (aspect > 0.6f && aspect < 1.6f) {
                            float sizeScore = 1f / (1f + Mathf.Abs(area - 64f * 80f) / (64f * 80f));
                            Rect rect = p.Rectangle;
                            float posScore = (rect.xMin > rootW * 0.35f && rect.xMin < rootW * 0.8f && rect.yMin > rootH * 0.2f && rect.yMin < rootH * 0.8f) ? 1f : 0f;
                            int childCount = 0;
                            foreach (BaseScreenComponent _ in p.Components) childCount++;
                            float childScore = 1f / (1f + childCount);
                            float score = sizeScore + posScore + 0.5f * childScore;
                            if (score > bestScore) { bestScore = score; best = p; }
                        }
                    }
                }
                foreach (BaseScreenComponent child in p.Components) if (child is Panel cp) Scan(cp);
            }
            Scan(root);
            return best;
        }

        // =====================================================================================================
        // PORTRAIT LOOK (v1.7.0, standalone; Conversation Mode has its own on its in-world portrait and this one
        // stays off while Conversation Mode is enabled, so the two never handle the same mouse).
        //   - Mouse wheel over the portrait zooms at the cursor, click-drag pans.
        //   - A fast flick switches Upper/Lower along the line from the Upper spot to the Lower spot set in the editor
        //     (vertical without spots): towards Lower = Lower portrait, the other way = Upper. Real Lower art only,
        //     never children (faction 514).
        //   - Where the spots overlap, zooming into that part of the Upper portrait cuts to the Lower one at the same
        //     view; wheel out at fit on Lower cuts back.
        // Settings: Look > PortraitLook, LookZoomMax, LookZoomSwitch, FlickSpeed, FlickDistance.
        // =====================================================================================================
        public static bool LookOn = true, LookZoomSwitch = true;
        public static float LookZoomMax = 4f, FlickSpeed = 2f, FlickDistance = 0.12f;
        const float FlickMaxTime = 0.35f, SwitchMinZoom = 1.3f, SwitchCover = 0.85f;
        ClickRecord lookRec;
        float lookZ = 1f, lookCx = 0.5f, lookCy = 0.5f;   // zoom and the view centre in portrait UV (v top-down)
        bool lookDrag;
        Vector2 dragStart, dragLast;
        float dragStartAt, dragCx0, dragCy0;
        LookView lookView;
        Panel lookPanel;
        DaggerfallTalkWindow lookWindow;
        bool? cmEnabled;

        bool ConversationModeEnabled()
        {
            if (!cmEnabled.HasValue)
            {
                try
                {
                    Mod cm = ModManager.Instance != null ? ModManager.Instance.GetMod("Conversation Mode") : null;
                    cmEnabled = cm != null && cm.Enabled;
                }
                catch { cmEnabled = false; }
                if (cmEnabled.Value) Debug.Log("[DynamicPortraits] Portrait look: Conversation Mode is enabled, it handles the look.");
            }
            return cmEnabled.Value;
        }

        class LookView : BaseScreenComponent
        {
            public Panel Source;
            public DynamicPortraitsMain Owner;
            public override void Draw()
            {
                base.Draw();
                if (Source == null || Owner == null) return;
                float z = Mathf.Max(1f, Owner.lookZ);
                Rect uv = new Rect(Owner.lookCx - 0.5f / z, 1f - Owner.lookCy - 0.5f / z, 1f / z, 1f / z);
                Rect r = Rectangle;
                if (Source.BackgroundTexture != null)
                    DaggerfallUI.DrawTextureWithTexCoords(r, Source.BackgroundTexture, uv);
                Panel ov = Owner.activeOverlayPanel;
                if (ov != null && ov.BackgroundTexture != null)
                    DaggerfallUI.DrawTextureWithTexCoords(r, ov.BackgroundTexture, uv);
            }
        }

        void ResetLookView()
        {
            lookZ = 1f; lookCx = lookCy = 0.5f; lookDrag = false;
        }

        void DetachLook()
        {
            if (lookPanel != null) lookPanel.Enabled = true;
            if (lookView != null && lookView.Parent is Panel) ((Panel)lookView.Parent).Components.Remove(lookView);
            lookView = null; lookPanel = null; lookWindow = null;
            ResetLookView();
        }

        void TickLook()
        {
            var ui = DaggerfallUI.UIManager;
            DaggerfallTalkWindow top = ui != null ? ui.TopWindow as DaggerfallTalkWindow : null;
            Panel src = activeAnimation != null ? activeAnimation.panel : null;
            if (!LookOn || top == null || top != currentTalkWindow || src == null || !(src.Parent is Panel) || ConversationModeEnabled())
            {
                if (lookWindow != null && (currentTalkWindow == null || lookWindow != currentTalkWindow)) DetachLook();
                else if (lookPanel != null && lookZ <= 1.0001f) lookPanel.Enabled = true;
                return;
            }
            if (lookWindow != currentTalkWindow || lookPanel != src)
            {
                DetachLook();
                lookWindow = currentTalkWindow;
                lookPanel = src;
                lookView = new LookView { Source = src, Owner = this };
                ((Panel)src.Parent).Components.Add(lookView);
            }
            lookView.Position = src.Position;
            lookView.Size = src.Size;
            lookView.HorizontalAlignment = src.HorizontalAlignment;
            lookView.VerticalAlignment = src.VerticalAlignment;

            Rect r;
            try { r = src.Rectangle; } catch { return; }
            if (r.width < 2f || r.height < 2f) return;
            Vector2 m = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);   // GUI space, y down
            bool hover = r.Contains(m);
            float now = Time.unscaledTime;

            float wheel = Input.mouseScrollDelta.y;
            if (hover && Mathf.Abs(wheel) > 0.01f)
            {
                if (wheel < 0f && lookZ <= 1.0001f && isLowerMode && TryLookSwitch(false)) wheel = 0f;
                if (Mathf.Abs(wheel) > 0.01f)
                {
                    float mx = (m.x - r.x) / r.width - 0.5f, my = (m.y - r.y) / r.height - 0.5f;
                    float cu = lookCx + mx / lookZ, cv = lookCy + my / lookZ;
                    float zn = Mathf.Clamp(lookZ * Mathf.Pow(1.15f, wheel), 1f, Mathf.Max(1f, LookZoomMax));
                    lookZ = zn;
                    lookCx = cu - mx / zn; lookCy = cv - my / zn;
                    ClampLookView();
                    if (wheel > 0f && !isLowerMode) TryLookSwitch(true);
                }
            }

            if (!lookDrag && hover && Input.GetMouseButtonDown(0))
            {
                lookDrag = true;
                dragStart = dragLast = m;
                dragStartAt = now;
                dragCx0 = lookCx; dragCy0 = lookCy;
            }
            if (lookDrag)
            {
                Vector2 d = m - dragLast;
                dragLast = m;
                if (d.sqrMagnitude > 0.01f)
                {
                    lookCx -= d.x / r.width / lookZ;
                    lookCy -= d.y / r.height / lookZ;
                    ClampLookView();
                }
                if (!Input.GetMouseButton(0))
                {
                    lookDrag = false;
                    Vector2 travel = m - dragStart;
                    travel.y = -travel.y;   // screen y up, like the flick direction
                    float h = Mathf.Max(1f, Screen.height);
                    float dt = Mathf.Max(0.001f, now - dragStartAt);
                    float dist = travel.magnitude / h;
                    Vector2 dir = FlickDir();
                    float along = travel.magnitude > 0.5f ? Vector2.Dot(travel.normalized, dir) : 0f;
                    if (dt <= FlickMaxTime && dist >= FlickDistance && dist / dt >= FlickSpeed && Mathf.Abs(along) >= 0.75f)
                    {
                        lookCx = dragCx0; lookCy = dragCy0;   // a flick is not a pan
                        LookFlick(along < 0f);   // v1.7.1 (user): flipped
                    }
                }
            }

            bool zoomed = lookZ > 1.0001f;
            src.Enabled = !zoomed;
            lookView.Enabled = zoomed;
        }

        void ClampLookView()
        {
            float h = 0.5f / Mathf.Max(1f, lookZ);
            lookCx = Mathf.Clamp(lookCx, h, 1f - h);
            lookCy = Mathf.Clamp(lookCy, h, 1f - h);
        }

        Vector2 FlickDir()
        {
            ClickRecord rec = lookRec;
            if (rec != null && rec.HasUpper && rec.HasLower && ClickHW > 0.001f)
            {
                Vector2 d = new Vector2((rec.X - rec.UX) / ClickHW, -(rec.Y - rec.UY));
                if (d.sqrMagnitude > 1e-6f) return d.normalized;
            }
            return new Vector2(0f, -1f);
        }

        bool LowerAllowed()
        {
            try
            {
                TalkManager tm = TalkManager.Instance;
                if (tm != null && tm.CurrentNPCType == TalkManager.NPCType.Static && tm.StaticNPC != null && tm.StaticNPC.Data.factionID == 514)
                    return false;   // children never get the Lower portrait
            }
            catch { }
            foreach (string cif in PortraitCifCandidates)
                if (TryLoadSingleFrame(cif, currentRecordId, Tag_Low, 0) != null) return true;
            return false;
        }

        void LookFlick(bool toLower)
        {
            if (toLower == isLowerMode) return;
            if (toLower && !LowerAllowed()) { Debug.Log("[DynamicPortraits] Portrait look: flick down ignored (no Lower art)."); return; }
            Debug.Log("[DynamicPortraits] Portrait look: flick to the " + (toLower ? "Lower" : "Upper") + " portrait.");
            ResetLookView();
            SetLower(toLower);
        }

        // Spot squares in sprite fractions (X across, Y down); a spot is Size sprite-heights tall.
        Rect SpotRect(float x, float y, float size)
        {
            float w = size * ClickHW;
            return Rect.MinMaxRect(x - w * 0.5f, y - size * 0.5f, x + w * 0.5f, y + size * 0.5f);
        }

        bool TryLookSwitch(bool toLower)
        {
            ClickRecord rec = lookRec;
            if (!LookZoomSwitch || rec == null || !rec.HasUpper || !rec.HasLower || ClickHW <= 0.001f) return false;
            if (toLower && (lookZ < SwitchMinZoom || !LowerAllowed())) return false;
            Rect from = toLower ? SpotRect(rec.UX, rec.UY, rec.USize) : SpotRect(rec.X, rec.Y, rec.Size);
            Rect to = toLower ? SpotRect(rec.X, rec.Y, rec.Size) : SpotRect(rec.UX, rec.UY, rec.USize);
            float hz = 0.5f / lookZ;
            Rect box = Rect.MinMaxRect(from.x + (lookCx - hz) * from.width, from.y + (lookCy - hz) * from.height,
                                       from.x + (lookCx + hz) * from.width, from.y + (lookCy + hz) * from.height);
            float w = Mathf.Min(box.xMax, to.xMax) - Mathf.Max(box.xMin, to.xMin);
            float h = Mathf.Min(box.yMax, to.yMax) - Mathf.Max(box.yMin, to.yMin);
            float cover = w > 0f && h > 0f && box.width > 0f && box.height > 0f ? w * h / (box.width * box.height) : 0f;
            if (cover < SwitchCover) return false;
            Debug.Log(string.Format("[DynamicPortraits] Portrait look: zoom switch to the {0} portrait (cover {1:0.00}).", toLower ? "Lower" : "Upper", cover));
            SetLower(toLower);
            lookZ = Mathf.Clamp(to.height / Mathf.Max(1e-4f, box.height), 1f, Mathf.Max(1f, LookZoomMax));
            lookCx = (box.center.x - to.x) / to.width;
            lookCy = (box.center.y - to.y) / to.height;
            ClampLookView();
            return true;
        }

        [Serializable] class FrameLoopConfig { public int[] loopFrames; }
    }

// --------------------------------------------------------------------
    // Manual Harmony Loader & Patches
    // --------------------------------------------------------------------
    public static class HarmonyLoader
    {
        private const string HarmonyAssemblyPath = "Mods/0Harmony.dll";
        private const string HarmonyPatchId = "com.meinkrank.dynamicportraits";

        // DP 1.8.0: every patch goes through the guard (provider's Harmony copy, patches checked and re-added)
        public static readonly HarmonyGuard Guard = new HarmonyGuard("[DynamicPortraits] ", HarmonyPatchId);

        public static bool Patched;
        public static float NextTry;
        static bool missingLogged;


        // v0.32.4 / DP 1.6.1: a Harmony provider mod (Daggerfall.Harmony) is installed: wait for ITS library and never
        // load a second 0Harmony.dll from disk. Two copies break mods that require exactly one shared library
        // (Sprite Sound Framework - Reverberated: "Expected one 0Harmony 2.4.2.0 shared with Daggerfall.Harmony").
        static bool HarmonyProviderModEnabled()
        {
            try
            {
                var mm = DaggerfallWorkshop.Game.Utility.ModSupport.ModManager.Instance;
                if (mm == null) return false;
                foreach (var m in mm.GetAllMods())
                {
                    if (m == null || !m.Enabled) continue;
                    string n = ((m.Title ?? "") + "|" + (m.FileName ?? "")).ToLowerInvariant();
                    if (n.Contains("harmony") && !n.Contains("conversation") && !n.Contains("portrait")) return true;
                }
            }
            catch { }
            return false;
        }

        // v1.6.3: Daggerfall.Harmony's SubModule.Start() calls UnpatchAll(null), which removes EVERY mod's patches.
        // Its GameObject is made in the same Start-stage init as ours, so its Start() runs on the next frame.
        // We patch from Update a couple of frames after our init, i.e. after that wipe. No checks run afterwards.
        public static int NotBeforeFrame = int.MaxValue;

        static bool providerWaitLogged;

        public static void ApplyPatches()
        {
            try
            {
                if (Patched) return;
                if (Time.frameCount < NotBeforeFrame) return;
                NextTry = Time.realtimeSinceStartup + 3f;
                // 1. Harmony: use the one another mod already loaded (e.g. a Harmony provider mod), else the DLL on disk.
                // 1.8.0: Daggerfall.Harmony's own copy wins over any other loaded copy; every copy is listed.
                Assembly harmonyAssembly = Guard.PickLoaded();
                if (harmonyAssembly == null && HarmonyProviderModEnabled())
                {
                    if (!providerWaitLogged) { providerWaitLogged = true; Debug.Log("[DynamicPortraits] Harmony provider mod enabled; waiting for its library (no second 0Harmony.dll)."); }
                    return;
                }
                if (harmonyAssembly == null)
                {
                    string fullPath = Path.Combine(Application.streamingAssetsPath, HarmonyAssemblyPath);
                    if (!File.Exists(fullPath))
                    {
                        if (!missingLogged)
                        {
                            missingLogged = true;
                            Debug.LogWarning($"[DynamicPortraits] Harmony not loaded yet and no DLL at {fullPath}; retrying every few seconds.");
                        }
                        return;
                    }
                    harmonyAssembly = Assembly.LoadFrom(fullPath);
                }
                if (!Guard.Init(harmonyAssembly)) { Patched = true; return; }

                // --- APPLY PATCH 1: Standard Portrait ---
                PatchTarget(
                    typeof(DaggerfallTalkWindow).GetMethod("SetNPCPortrait", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
                    typeof(PortraitPatches).GetMethod("SetNPCPortrait_Postfix", BindingFlags.Static | BindingFlags.Public));

                // --- APPLY PATCH 2: Reaction Rolls ---
                PatchTarget(
                    typeof(TalkManager).GetMethod("GetReactionToPlayer_0_1_2", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
                    typeof(PortraitPatches).GetMethod("ReactionRoll_Postfix", BindingFlags.Static | BindingFlags.Public));

                // --- APPLY PATCH 3: Advanced Dialogue (Soft Dependency) ---
                // We search for ADTalkWindow safely so the mod doesn't crash if AD is missing
                Type adType = Type.GetType("DaggerfallWorkshop.Game.UserInterface.ADTalkWindow");
                if (adType == null)
                {
                    // Fallback: Check all loaded assemblies in case it's in a different assembly
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        adType = asm.GetType("DaggerfallWorkshop.Game.UserInterface.ADTalkWindow");
                        if (adType != null) break;
                    }
                }

                if (adType != null)
                {
                    PatchTarget(
                        adType.GetMethod("SetNPCPortrait", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
                        typeof(PortraitPatches).GetMethod("SetNPCPortrait_Postfix", BindingFlags.Static | BindingFlags.Public));
                    Debug.Log("[DynamicPortraits] Advanced Dialogue compatibility applied.");
                }

                Patched = true;
                Debug.Log("[DynamicPortraits] Harmony patches applied manually (Harmony " + Guard.LibraryName + ").");
            }
            catch (Exception ex)
            {
                Patched = true;   // don't retry (and patch twice) after a partial failure
                Debug.LogError($"[DynamicPortraits] Error applying patches: {ex}");
            }
        }

        static void PatchTarget(MethodInfo original, MethodInfo postfix)
        {
            if (original == null || postfix == null) return;
            Guard.Apply(original, postfix, false);
        }
    }

    // This class holds the actual logic, decoupled from Harmony attributes
    public static class PortraitPatches
    {
        public static void SetNPCPortrait_Postfix(DaggerfallTalkWindow __instance, DaggerfallTalkWindow.FacePortraitArchive facePortraitArchive, int recordId)
        {
            // v1.7.2 (audit): never let an exception escape into DFU's talk flow
            try
            {
                if (DynamicPortraitsMain.Instance != null)
                    DynamicPortraitsMain.Instance.OnPortraitSet(__instance, facePortraitArchive, recordId);
            }
            catch (Exception e) { UnityEngine.Debug.LogError("[DynamicPortraits] Portrait set failed: " + e); }
        }

        public static void ReactionRoll_Postfix(int __result)
        {
            try
            {
                if (DynamicPortraitsMain.Instance != null)
                    DynamicPortraitsMain.Instance.OnReactionRoll(__result);
            }
            catch (Exception e) { UnityEngine.Debug.LogError("[DynamicPortraits] Reaction failed: " + e); }
        }
    }

// Harmony guard (DP 1.8.0 / CM v0.77.0, user 2026-12-20: "his 1.4.3 fix for mods going silent when a second Harmony copy is
// loaded"; idea from Sprite Sound Framework - Reverberated 1.4.3, see research/ssf-reverberated-study.md).
//
// Before this, DP took the first loaded assembly that had HarmonyLib.Harmony and never looked again. When two
// copies of 0Harmony are loaded (Better Town Performance ships its own), patches made through one copy can drop
// the other copy's patches, and the mod goes silent with nothing in the log.
//
//   1. Library: Daggerfall.Harmony's own copy first (the one every other mod shares), else the first loaded copy.
//      Every copy is listed in Player.log; more than one is a warning naming them.
//   2. Every patch DP makes is remembered (original, our method, prefix/postfix).
//   3. Check: one frame after patching, 2 s later, then every 20 s and 1 s after each door transition / game load,
//      Harmony.GetPatchInfo must still list OUR owner id with OUR method. A missing one is added again (at most
//      3 times per method, each time a warning). Only our own patches are ever added; nothing of another mod is
//      removed (no UnpatchAll).
//   4. Other copies: if another copy has patches on one of our methods but does not know ours, that copy rebuilt
//      the method without us. That is only reported (once per method): re-patching would fight the other mod.
//
// Everything goes through reflection: DP has no compile-time reference to Harmony.

    public sealed class HarmonyGuard
    {
        const int MaxReapply = 3;
        const float FirstCheckDelay = 2f, CheckEvery = 20f;

        sealed class Entry
        {
            public MethodBase Original;
            public MethodInfo Method;
            public bool Prefix;
            public int Reapplied;
            public bool GaveUp, ForeignWarned;
        }

        readonly string tag, id;
        readonly List<Entry> entries = new List<Entry>();
        readonly List<KeyValuePair<string, MethodInfo>> otherCopies = new List<KeyValuePair<string, MethodInfo>>();
        object harmony;
        MethodInfo patchMethod, getPatchInfo;
        bool fiveParams;
        Type harmonyMethodType;
        int checkFrame = -1;
        float nextCheck = -1f;
        bool firstReported;

        public int Count { get { return entries.Count; } }
        public int Reapplied { get; private set; }
        public int Missing { get; private set; }
        public int ForeignDrops { get; private set; }
        public int Checks { get; private set; }
        public string LibraryName { get; private set; }
        public bool Ready { get { return harmony != null && patchMethod != null; } }

        public HarmonyGuard(string logTag, string harmonyId)
        {
            tag = logTag;
            id = harmonyId;
        }

        static bool HasHarmony(Assembly a)
        {
            try { return a != null && a.GetType("HarmonyLib.Harmony", false) != null; } catch { return false; }
        }

        // Daggerfall.Harmony's copy: its HarmonyRef derives from HarmonyLib.Harmony (the same check SSF does).
        static Assembly ProviderLibrary()
        {
            try
            {
                var mm = ModManager.Instance;
                if (mm == null) return null;
                foreach (Mod m in mm.GetAllMods())
                {
                    if (m == null || !m.Enabled) continue;
                    string n = ((m.Title ?? "") + "|" + (m.FileName ?? "")).ToLowerInvariant();
                    if (!n.Contains("harmony")) continue;
                    Type r = null;
                    try { r = m.GetCompiledType("Daggerfall.Harmony.HarmonyRef"); } catch { }
                    if (r != null && r.BaseType != null && HasHarmony(r.BaseType.Assembly)) return r.BaseType.Assembly;
                }
            }
            catch { }
            return null;
        }

        static List<Assembly> AllLibraries()
        {
            var list = new List<Assembly>();
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                if (HasHarmony(a)) list.Add(a);
            return list;
        }

        // The library to patch with, or null when none is loaded yet. Logs the choice and every copy once.
        public Assembly PickLoaded()
        {
            List<Assembly> all = AllLibraries();
            if (all.Count == 0) return null;
            Assembly provider = ProviderLibrary();
            Assembly lib = provider != null && all.Contains(provider) ? provider : all[0];
            var names = new List<string>();
            for (int i = 0; i < all.Count; i++)
                names.Add("#" + (i + 1) + " " + all[i].FullName + (all[i] == lib ? " (used)" : ""));
            string line = tag + "Harmony library: " + lib.GetName().Name + " " + lib.GetName().Version
                + (provider != null && lib == provider ? " from Daggerfall.Harmony" : " (first loaded copy)") + "; loaded copies: " + string.Join(" | ", names.ToArray());
            if (all.Count > 1)
                Debug.LogWarning(line + ". More than one Harmony copy is loaded (a mod ships its own 0Harmony). Patches made through another copy can silently drop ours; DP checks its patches and adds missing ones again.");
            else
                Debug.Log(line);
            return lib;
        }

        // Builds the Harmony instance and finds Patch / GetPatchInfo. False = unusable library.
        public bool Init(Assembly lib)
        {
            Type harmonyType = lib.GetType("HarmonyLib.Harmony");
            harmonyMethodType = lib.GetType("HarmonyLib.HarmonyMethod");
            if (harmonyType == null || harmonyMethodType == null) { Debug.LogError(tag + "Harmony types not found."); return false; }
            LibraryName = lib.GetName().Name + " " + lib.GetName().Version;
            foreach (MethodInfo m in harmonyType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.Name != "Patch") continue;
                ParameterInfo[] p = m.GetParameters();
                if ((p.Length == 4 || p.Length == 5) && p[0].ParameterType == typeof(MethodBase) && p[1].ParameterType.Name == "HarmonyMethod")
                {
                    patchMethod = m;
                    fiveParams = p.Length == 5;
                    break;
                }
            }
            if (patchMethod == null) { Debug.LogError(tag + "Harmony Patch method not found."); return false; }
            getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(MethodBase) }, null);
            if (getPatchInfo == null) Debug.LogWarning(tag + "Harmony.GetPatchInfo not found; patches can't be checked after start-up.");
            harmony = harmonyType.GetConstructor(new[] { typeof(string) }).Invoke(new object[] { id });

            otherCopies.Clear();
            foreach (Assembly a in AllLibraries())
            {
                if (a == lib) continue;
                Type t = a.GetType("HarmonyLib.Harmony", false);
                MethodInfo g = t != null ? t.GetMethod("GetPatchInfo", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(MethodBase) }, null) : null;
                if (g != null) otherCopies.Add(new KeyValuePair<string, MethodInfo>(a.FullName, g));
            }
            checkFrame = Time.frameCount + 1;
            return true;
        }

        // Patches and remembers it. Throws like Harmony does (callers keep their own try/catch).
        public void Apply(MethodBase original, MethodInfo method, bool prefix)
        {
            Invoke(original, method, prefix);
            foreach (Entry e in entries)
                if (e.Original == original && e.Method == method && e.Prefix == prefix) return;
            entries.Add(new Entry { Original = original, Method = method, Prefix = prefix });
        }

        void Invoke(MethodBase original, MethodInfo method, bool prefix)
        {
            object hm = harmonyMethodType.GetConstructor(new[] { typeof(MethodInfo) }).Invoke(new object[] { method });
            object[] args = fiveParams
                ? new object[] { original, prefix ? hm : null, prefix ? null : hm, null, null }
                : new object[] { original, prefix ? hm : null, prefix ? null : hm, null };
            patchMethod.Invoke(harmony, args);
        }

        // Door transition / game load: check soon (another mod may patch on load).
        public void CheckSoon(float delay)
        {
            if (!Ready || entries.Count == 0) return;
            float t = Time.realtimeSinceStartup + delay;
            if (nextCheck < 0f || t < nextCheck) nextCheck = t;
        }

        // Call every frame; does nothing until a check is due.
        public void Tick()
        {
            if (!Ready || entries.Count == 0 || getPatchInfo == null) return;
            float now = Time.realtimeSinceStartup;
            if (checkFrame >= 0)
            {
                if (Time.frameCount < checkFrame) return;
                checkFrame = -1;
                Check();
                nextCheck = now + FirstCheckDelay;
                return;
            }
            if (nextCheck >= 0f && now < nextCheck) return;
            Check();
            nextCheck = now + CheckEvery;
        }

        static object Member(object o, string name)
        {
            if (o == null) return null;
            Type t = o.GetType();
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public);
            if (f != null) return f.GetValue(o);
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            return p != null ? p.GetValue(o, null) : null;
        }

        // info = Harmony's Patches object for a method; list = "Prefixes" / "Postfixes".
        bool Lists(object info, string list, MethodInfo method)
        {
            IEnumerable patches = Member(info, list) as IEnumerable;
            if (patches == null) return false;
            foreach (object p in patches)
                if (Member(p, "owner") as string == id && method.Equals(Member(p, "PatchMethod"))) return true;
            return false;
        }

        bool KnowsOwner(object info)
        {
            foreach (string list in new[] { "Prefixes", "Postfixes", "Transpilers", "Finalizers" })
            {
                IEnumerable patches = Member(info, list) as IEnumerable;
                if (patches == null) continue;
                foreach (object p in patches)
                    if (Member(p, "owner") as string == id) return true;
            }
            return false;
        }

        static bool AnyPatches(object info)
        {
            foreach (string list in new[] { "Prefixes", "Postfixes", "Transpilers", "Finalizers" })
            {
                IEnumerable patches = Member(info, list) as IEnumerable;
                if (patches != null) foreach (object p in patches) return true;
            }
            return false;
        }

        static string Name(MethodBase m) { return m.DeclaringType != null ? m.DeclaringType.Name + "." + m.Name : m.Name; }

        // Returns the number of our patches that are in place right now (missing ones are added again first).
        public int Check()
        {
            if (!Ready || getPatchInfo == null) return entries.Count;
            Checks++;
            int ok = 0, missing = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (Entry e in entries)
            {
                bool present;
                try { present = Lists(getPatchInfo.Invoke(null, new object[] { e.Original }), e.Prefix ? "Prefixes" : "Postfixes", e.Method); }
                catch { present = true; }   // can't tell: never re-patch on a failed read
                if (!present)
                {
                    missing++;
                    if (e.Reapplied < MaxReapply)
                    {
                        e.Reapplied++;
                        Reapplied++;
                        try
                        {
                            Invoke(e.Original, e.Method, e.Prefix);
                            Debug.LogWarning(tag + "Harmony check: our " + (e.Prefix ? "prefix" : "postfix") + " on " + Name(e.Original)
                                + " was gone (another mod removed or replaced it); added again (" + e.Reapplied + "/" + MaxReapply + ").");
                            present = true;
                        }
                        catch (Exception ex) { Debug.LogWarning(tag + "Harmony check: adding " + Name(e.Original) + " again failed: " + ex.Message); }
                    }
                    else if (!e.GaveUp)
                    {
                        e.GaveUp = true;
                        Debug.LogWarning(tag + "Harmony check: " + Name(e.Original) + " keeps losing our patch; stopped adding it again. Another mod clears patches repeatedly; that DP feature may not work.");
                    }
                }
                if (present) ok++;
                if (!e.ForeignWarned)
                    foreach (var other in otherCopies)
                    {
                        object info = null;
                        try { info = other.Value.Invoke(null, new object[] { e.Original }); } catch { }
                        if (info == null || !AnyPatches(info) || KnowsOwner(info)) continue;
                        e.ForeignWarned = true;
                        ForeignDrops++;
                        Debug.LogWarning(tag + "Harmony check: another Harmony copy (" + other.Key + ") has patched " + Name(e.Original)
                            + " without knowing CM's patch, so DP's hook there may be silent. Remove the extra 0Harmony copy (keep Daggerfall.Harmony's).");
                        break;
                    }
            }
            Missing = missing;
            if (!firstReported)
            {
                firstReported = true;
                Debug.Log(string.Format(tag + "Harmony check: {0} of {1} patch(es) in place after start-up ({2}), {3:0.00} ms.", ok, entries.Count, LibraryName, sw.Elapsed.TotalMilliseconds));
            }
            else if (missing > 0 || false)
                Debug.Log(string.Format(tag + "Harmony check #{0}: {1} of {2} in place, {3} were missing, {4:0.00} ms.", Checks, ok, entries.Count, missing, sw.Elapsed.TotalMilliseconds));
            return ok;
        }

        // Self-test: every remembered patch is in place (after the check's own repair).
        public string TestRun()
        {
            if (!Ready) return "ok";   // Harmony not available: nothing to check
            if (entries.Count == 0) return "FAIL no patches remembered";
            int ok = Check();
            return ok == entries.Count ? "ok" : "FAIL " + (entries.Count - ok) + " of " + entries.Count + " patch(es) missing";
        }
    }

// Own log file (DP 1.8.0 / CM v0.77.0, user 2026-12-20: "Own log file: it writes to its own file that can be turned on and off
// live, without touching Player.log."; idea from Sprite Sound Framework - Reverberated's SpriteSoundLog).
//
// Setting Options > OwnLogFile (ON by default since 1.8.1, user 2026-12-20; was OFF in 1.8.0; testers' Player.log files keep DP's lines
// unless they turn it on). While on, every Unity log line that starts with "[DynamicPortraits]" (DP's normal
// lines, tester log lines, freeze-watch lines) goes to DP-log.txt instead of Player.log. Warnings, errors and
// exceptions go to BOTH files, so a tester's Player.log still shows anything that went wrong.
//   - File: next to Player.log (Application.persistentDataPath), the same folder as CM-freeze-watch.txt.
//   - The first time it is turned on in a game session, the last session's file is kept as DP-log-prev.txt and a
//     fresh file starts; turning it off and on again in the same session appends ("resumed").
//   - It is a filter in front of Unity's log handler; every other mod's line passes through untouched. If another
//     mod replaces the handler after us, DP's lines simply stay in Player.log.
//   - A disk error turns the file off for the session (one warning) and lines go to Player.log again.

    public static class LogFile
    {
        const string Prefix = "[DynamicPortraits]";
        const string FileName = "DP-log.txt", PrevName = "DP-log-prev.txt";

        sealed class Filter : ILogHandler
        {
            public ILogHandler Next;
            public void LogFormat(LogType type, UnityEngine.Object context, string format, params object[] args)
            {
                if (Enabled && !failed && args != null && args.Length == 1 && format == "{0}")
                {
                    string s = args[0] as string;
                    if (s != null && s.StartsWith(Prefix, StringComparison.Ordinal) && Write(type, s) && type == LogType.Log)
                        return;   // plain lines only in our file; warnings and errors also reach Player.log
                }
                Next.LogFormat(type, context, format, args);
            }
            public void LogException(Exception exception, UnityEngine.Object context) { Next.LogException(exception, context); }
        }

        static readonly object Gate = new object();
        static Filter filter;
        static StreamWriter writer;
        static bool rotated, failed;
        public static bool Enabled { get; private set; }
        public static string Path { get; private set; }

        public static void SetEnabled(bool on)
        {
            lock (Gate)
            {
                if (on == Enabled) return;
                if (!on)
                {
                    Write(LogType.Log, Prefix + " Own log file turned off; lines go to Player.log again.");
                    Enabled = false;
                    Close();
                    Debug.Log(Prefix + " Own log file off.");
                    return;
                }
                failed = false;
                if (!Open()) return;
                if (filter == null)
                {
                    filter = new Filter { Next = Debug.unityLogger.logHandler };
                    Debug.unityLogger.logHandler = filter;
                    Application.quitting += () => { lock (Gate) { Enabled = false; Close(); } };
                }
                else if (Debug.unityLogger.logHandler != filter)
                {
                    // another mod put its own handler in front since: chain behind it again (never drop theirs)
                    filter.Next = Debug.unityLogger.logHandler;
                    Debug.unityLogger.logHandler = filter;
                }
                Enabled = true;
                Debug.Log(Prefix + " Own log file on: DP's lines now go to " + Path + " (warnings and errors also stay in Player.log).");
            }
        }

        static bool Open()
        {
            try
            {
                string folder = Application.persistentDataPath;
                Path = System.IO.Path.Combine(folder, FileName);
                string prev = System.IO.Path.Combine(folder, PrevName);
                var stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                bool resumed = rotated;
                try
                {
                    if (!rotated && stream.Length > 0)
                        using (var backup = new FileStream(prev, FileMode.Create, FileAccess.Write, FileShare.Read))
                            stream.CopyTo(backup);
                    if (rotated) stream.Position = stream.Length;
                    else { stream.Position = 0; stream.SetLength(0); }
                    rotated = true;
                    writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
                    stream = null;   // the writer owns it now
                    writer.AutoFlush = true;
                    writer.WriteLine((resumed ? "# DP log resumed (same session) " : "# DP log session opened ")
                        + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
                }
                finally { if (stream != null) stream.Dispose(); }
                return true;
            }
            catch (Exception ex)
            {
                failed = true;
                Close();
                Debug.LogWarning(Prefix + " Own log file can't be written (" + ex.Message + "); DP's lines stay in Player.log.");
                return false;
            }
        }

        static bool Write(LogType type, string line)
        {
            lock (Gate)
            {
                if (writer == null || failed) return false;
                try
                {
                    string level = type == LogType.Log ? "" : type == LogType.Warning ? "WARN " : "ERROR ";
                    writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + " " + level + line);
                    return true;
                }
                catch (Exception)
                {
                    failed = true;
                    Close();
                    return false;   // the caller passes the line on to Player.log
                }
            }
        }

        static void Close()
        {
            StreamWriter w = writer;
            writer = null;
            if (w != null) { try { w.Dispose(); } catch { } }
        }

        // Self-test: when on, the file is open.
        public static string TestRun()
        {
            if (!Enabled) return "ok";
            return writer != null ? "ok" : "FAIL on but no file open";
        }
    }

    // 1.9.0 (user 2026-12-20, SFW integration into Weeberfall DE): Weeberfall's censor script decides which file a
    // portrait frame name loads while its Censored setting is on ("<name>_Cen-N", or missing: no censored Lower
    // means no Lower). Found by reflection, so DP works the same without Weeberfall.
    static class CensorBridge
    {
        static bool searched;
        static Func<string, string> resolve;
        static PropertyInfo onProp, genProp;
        static float nextSearch;
        // 1.11.1 perf: assemblies already searched without the type are not searched again (a loaded assembly never gains a
        // type), so the 5 s re-check no longer walks every mod assembly when Weeberfall's censor is not installed; and On /
        // Generation are read through delegates (no reflection call + boxing every frame).
        static readonly System.Collections.Generic.HashSet<System.Reflection.Assembly> noCensor = new System.Collections.Generic.HashSet<System.Reflection.Assembly>();
        static Func<bool> onGet;
        static Func<int> genGet;
        static Func<string, string> talkName;   // 1.12.0: censor 1.1.0 Mixed look (optional)
        static Func<int> talkPortraitGet;
        static Func<string, string> censoredName;   // 1.13.0: censor 1.2.0 (preload of censored portraits, optional)
        static Func<GameObject, bool> censoredNow;

        static bool Find()
        {
            if (resolve != null) return true;
            if (searched && Time.realtimeSinceStartup < nextSearch) return false;
            searched = true;
            nextSearch = Time.realtimeSinceStartup + 5f;
            try
            {
                foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (noCensor.Contains(a)) continue;
                    Type t = null;
                    try { t = a.GetType("WeeberfallCensor.Censor", false); } catch { }
                    if (t == null) { noCensor.Add(a); continue; }
                    MethodInfo m = t.GetMethod("Resolve", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(string) }, null);
                    onProp = t.GetProperty("On", BindingFlags.Static | BindingFlags.Public);
                    genProp = t.GetProperty("Generation", BindingFlags.Static | BindingFlags.Public);
                    if (m == null || onProp == null || genProp == null) { Debug.LogWarning("[DynamicPortraits] Weeberfall censor script found, but not its Resolve/On/Generation; censored portraits off."); return false; }
                    resolve = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), m);
                    try { onGet = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), onProp.GetGetMethod()); } catch { onGet = null; }
                    try { genGet = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), genProp.GetGetMethod()); } catch { genGet = null; }
                    try
                    {
                        MethodInfo tn = t.GetMethod("TalkName", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(string) }, null);
                        PropertyInfo tp = t.GetProperty("TalkCensoredPortrait", BindingFlags.Static | BindingFlags.Public);
                        if (tn != null && tp != null)
                        {
                            talkName = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), tn);
                            talkPortraitGet = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), tp.GetGetMethod());
                        }
                    }
                    catch { talkName = null; talkPortraitGet = null; }
                    try
                    {
                        MethodInfo cn = t.GetMethod("CensoredName", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(string) }, null);
                        MethodInfo cw = t.GetMethod("CensoredNow", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(GameObject) }, null);
                        if (cn != null && cw != null)
                        {
                            censoredName = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), cn);
                            censoredNow = (Func<GameObject, bool>)Delegate.CreateDelegate(typeof(Func<GameObject, bool>), cw);
                        }
                    }
                    catch { censoredName = null; censoredNow = null; }
                    Debug.Log("[DynamicPortraits] Weeberfall censor script found: portraits follow its Censored setting" + (talkName != null ? " and its Mixed look (per NPC)" : "") + (censoredName != null ? ", censored portraits preloaded." : "."));
                    return true;
                }
            }
            catch (Exception e) { Debug.LogWarning("[DynamicPortraits] Weeberfall censor lookup failed: " + e.Message); }
            return false;
        }

        public static bool On { get { try { return Find() && (onGet != null ? onGet() : (bool)onProp.GetValue(null, null)); } catch { return false; } } }
        public static int Generation { get { try { return Find() ? (genGet != null ? genGet() : (int)genProp.GetValue(null, null)) : 0; } catch { return 0; } } }

        // The file to load for a frame name; the same name when not censored, null = counts as missing.
        public static string Physical(string name)
        {
            if (!On) return name;
            try { return resolve(name); } catch { return name; }
        }

        // 1.12.0: the talk partner's portrait record when they show their censored version in the Mixed look, else -1.
        public static int TalkPortrait { get { try { return Find() && talkPortraitGet != null ? talkPortraitGet() : -1; } catch { return -1; } } }

        // 1.12.0: the name to cache and load for a frame during the current talk (Mixed look); the same name otherwise.
        public static string TalkName(string name)
        {
            if (On || talkName == null) return name;   // (On runs Find first) Censored look: Physical does it, as before
            try { return talkName(name); } catch { return name; }
        }

        // 1.13.0 (censor 1.2.0): in the Mixed look, true when this NPC shows its censored version (decided now if the
        // censor's scan has not reached it). False in the Censored look (Physical already covers it) or without censor 1.2.0.
        public static bool MixedCensoredNpc(GameObject npc)
        {
            if (On || censoredNow == null || npc == null) return false;
            try { return censoredNow(npc); } catch { return false; }
        }

        // 1.13.0: the cache key / file of a frame for an NPC that shows its censored version in the Mixed look (the same
        // name GetFrame gets from TalkName during the talk with it); null = missing.
        public static string MixedCensoredName(string name)
        {
            if (censoredName == null) return name;
            try { return censoredName(name); } catch { return name; }
        }

        // 1.13.0: the talk partner's censored version may show a REGULAR Lower mood (sidecar CenLowerFrom): its Lower name
        // comes back unchanged instead of "_Cen" or missing.
        public static bool LowerBorrowable(int portrait)
        {
            if (On || talkName == null || portrait < 0 || TalkPortrait != portrait) return false;
            foreach (string cif in new[] { "TFAC00I0.RCI", "FACES.CIF" })
                foreach (string mood in new[] { "", "_Hap", "_Ang" })
                {
                    string n = cif + "_" + portrait + "_Low" + mood + "-0";
                    if (TalkName(n) == n) return true;
                }
            return false;
        }

        // True while censored when this portrait has a censored set (any cif); in the Mixed look, for the talk partner's
        // censored portrait (1.12.0).
        public static bool IsCensoredPortrait(int portrait)
        {
            if (portrait < 0) return false;
            if (!On) return TalkPortrait == portrait;
            foreach (string cif in new[] { "TFAC00I0.RCI", "FACES.CIF", "CHLD00I0.RCI" })
            {
                string n = cif + "_" + portrait + "-0";
                string r = Physical(n);
                if (r != null && r != n) return true;
            }
            return false;
        }
    }

    // NPC SIDECAR FILES (censor step 2, user go 2026-12-23 03:04; format doc research/npc-sidecar-format.md).
    // Everything that is not NPC Flat Replacer's own data (portrait spots, tags, mouth places, NPC tags, censor keys,
    // look, Lower borrow) lives in StreamingAssets/ConversationMode/<same file name as the NPCFR json>, so the NPCFR
    // JSONs stay plain NPCFR. A reader calls Merge(npcfrFileName, npcfrText) and parses the result as before: each
    // record gets the sidecar keys merged in. Order per key: the sidecar record (matched by replacer identity:
    // ReplaceTextureArchive + ReplaceTextureRecord + FlatPortrait, + FlatTextureName for custom-name records), then the
    // old key in the NPCFR record itself, then the sidecar's file "Default" block. A sidecar value of null removes the key.
    // No sidecar file = the text comes back unchanged (exactly today's behaviour).
    internal static class NpcSidecar
    {
        public const string Folder = "ConversationMode";
        const string SidecarLogTag = "[DynamicPortraits] ";
        public static readonly string[] Keys = {
            "PortraitFocus", "PortraitFocusCen", "PortraitTags", "PortraitTagsCen", "MouthOverlay", "MouthOverlayCen",
            "NpcTags", "CensoredHide", "Look", "LookCen", "CenLowerFrom", "BodyMask", "BodyMaskCen", "Outfit", "OutfitCen" };
        // Keys this reader does not need (set once by the reader's own code before the first Merge, e.g. DP / censor / game
        // link: { "BodyMask", "BodyMaskCen" }), so big values it never reads are not copied into the NPCFR text. Null = all.
        public static string[] Skip;

        sealed class Side
        {
            public long Stamp;
            public Dictionary<string, fsData> Default;
            public readonly Dictionary<string, Dictionary<string, fsData>> ByIdentity = new Dictionary<string, Dictionary<string, fsData>>(StringComparer.Ordinal);
        }
        static readonly Dictionary<string, Side> sides = new Dictionary<string, Side>(StringComparer.OrdinalIgnoreCase);
        public static int Files, Records, Merged;

        public static string PathOf(string npcfrFileName)
        {
            return System.IO.Path.Combine(System.IO.Path.Combine(Application.streamingAssetsPath, Folder), System.IO.Path.GetFileName(npcfrFileName));
        }

        static int Int(Dictionary<string, fsData> d, string key, int fallback)
        {
            fsData v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return fallback;
            if (v.IsInt64) return (int)v.AsInt64;
            if (v.IsDouble) return (int)v.AsDouble;
            if (v.IsString) { int i; if (int.TryParse(v.AsString, out i)) return i; }
            return fallback;
        }

        /// <summary>Replacer identity of a record (NPCFR record or sidecar record).</summary>
        public static string Identity(Dictionary<string, fsData> d)
        {
            string id = Int(d, "ReplaceTextureArchive", -1) + "|" + Int(d, "ReplaceTextureRecord", -1) + "|" + Int(d, "FlatPortrait", -1);
            fsData n;
            if (d != null && d.TryGetValue("FlatTextureName", out n) && n != null && n.IsString)
            {
                string s = n.AsString.Trim();
                if (s.Length > 0 && s != "-1") id += "|" + s;
            }
            return id;
        }

        static Side Load(string npcfrFileName)
        {
            string path = PathOf(npcfrFileName);
            long stamp;
            try { if (!System.IO.File.Exists(path)) { sides.Remove(npcfrFileName); return null; } stamp = System.IO.File.GetLastWriteTimeUtc(path).Ticks; }
            catch { return null; }
            Side s;
            if (sides.TryGetValue(npcfrFileName, out s) && s.Stamp == stamp) return s;
            s = new Side { Stamp = stamp };
            try
            {
                string text = System.IO.File.ReadAllText(path);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                fsData data;
                if (fsJsonParser.Parse(text, out data).Failed || data == null || !data.IsDictionary)
                {
                    Debug.LogWarning(SidecarLogTag + "Sidecar " + System.IO.Path.GetFileName(path) + " is not a JSON object; ignored.");
                    s.Default = null;
                }
                else
                {
                    var root = data.AsDictionary;
                    fsData def, recs;
                    if (root.TryGetValue("Default", out def) && def != null && def.IsDictionary) s.Default = def.AsDictionary;
                    if (root.TryGetValue("Records", out recs) && recs != null && recs.IsList)
                        foreach (fsData r in recs.AsList)
                            if (r != null && r.IsDictionary) s.ByIdentity[Identity(r.AsDictionary)] = r.AsDictionary;
                    Files++;
                    Records += s.ByIdentity.Count;
                }
            }
            catch (Exception e) { Debug.LogWarning(SidecarLogTag + "Sidecar " + System.IO.Path.GetFileName(path) + " not read: " + e.Message); }
            sides[npcfrFileName] = s;
            return s;
        }

        /// <summary>The NPCFR JSON text with this file's sidecar merged into every record; the same text when there is
        /// no sidecar or the text is not an NPCFR list.</summary>
        public static string Merge(string npcfrFileName, string text)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(npcfrFileName)) return text;
            Side s = Load(npcfrFileName);
            if (s == null || (s.Default == null && s.ByIdentity.Count == 0)) return text;
            try
            {
                string t = text[0] == '\uFEFF' ? text.Substring(1) : text;
                fsData data;
                if (fsJsonParser.Parse(t, out data).Failed || data == null || !data.IsList) return text;
                foreach (fsData item in data.AsList)
                {
                    if (item == null || !item.IsDictionary) continue;
                    var d = item.AsDictionary;
                    Dictionary<string, fsData> rec;
                    s.ByIdentity.TryGetValue(Identity(d), out rec);
                    foreach (string key in Keys)
                    {
                        if (Skip != null && Array.IndexOf(Skip, key) >= 0) continue;
                        fsData v;
                        if (rec != null && rec.TryGetValue(key, out v))
                        {
                            if (v == null || v.IsNull) d.Remove(key); else d[key] = v;
                            Merged++;
                        }
                        else if (d.ContainsKey(key)) { }   // the old key in the NPCFR record
                        else if (s.Default != null && s.Default.TryGetValue(key, out v) && v != null && !v.IsNull) d[key] = v;
                    }
                }
                return fsJsonPrinter.CompressedJson(data);
            }
            catch (Exception e) { Debug.LogWarning(SidecarLogTag + "Sidecar merge for " + npcfrFileName + " failed: " + e.Message); return text; }
        }

        /// <summary>Self-test on made-up text (no files needed).</summary>
        public static string TestRun()
        {
            var fails = new List<string>();
            fsData a, b;
            fsJsonParser.Parse("{\"ReplaceTextureArchive\":182,\"ReplaceTextureRecord\":3,\"FlatPortrait\":6918203,\"FlatTextureName\":\"-1\"}", out a);
            fsJsonParser.Parse("{\"ReplaceTextureArchive\":182,\"ReplaceTextureRecord\":3,\"FlatPortrait\":6918203}", out b);
            if (Identity(a.AsDictionary) != Identity(b.AsDictionary)) fails.Add("identity: FlatTextureName -1 must not count");
            if (Identity(a.AsDictionary) != "182|3|6918203") fails.Add("identity " + Identity(a.AsDictionary));
            if (Merge("no-such-file-" + Guid.NewGuid().ToString("N") + ".json", "[{\"FlatPortrait\":1}]") != "[{\"FlatPortrait\":1}]") fails.Add("no sidecar must keep the text");
            return fails.Count == 0 ? "ok" : "FAIL " + string.Join("; ", fails.ToArray());
        }
    }
}
