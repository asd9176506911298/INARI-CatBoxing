using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

namespace CatBoxing
{
    [BepInPlugin("com.yuki.inari.catboxing", "CatBoxing", "1.0.0")]
    [BepInProcess("Inari.exe")]
    [DefaultExecutionOrder(31000)]
    public sealed class CatBoxingPlugin : BaseUnityPlugin
    {
        private static readonly FieldInfo ClimbVisualActiveField = typeof(PlayerStateMachine).GetField(
            "_climbVisualActive",
            BindingFlags.Instance | BindingFlags.NonPublic
        );

        private static readonly FieldInfo EffectStylesField = typeof(PlayerRunTimeEffectManager).GetField(
            "styles",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public
        );

        // Afterimage keys used by the player (see PlayerGhostPresentation / PlayerRunTimeEffectManager).
        private const string GhostStampKey = "Ghost"; // speed buff afterimage
        private const string DashStampKey = "Dash";   // dash afterimage

        private static CatBoxingPlugin instance;
        private Harmony harmony;
        private Vector3 lastColliderCenter;

        private readonly List<Sprite> spriteFrames = new List<Sprite>();

        private ConfigEntry<Key> toggleKeyConfig;
        private ConfigEntry<bool> enabledOnStartConfig;
        private ConfigEntry<float> framesPerSecondConfig;
        private ConfigEntry<float> pixelsPerUnitConfig;
        private ConfigEntry<float> heightScaleConfig;
        private ConfigEntry<float> climbHeightScaleConfig;   // Separate scale used while climbing
        private ConfigEntry<float> verticalOffsetConfig;

        private SpriteRenderer sourceRenderer;
        private bool wasSourceHidden;
        private bool isReplacing;
        private bool isModEnabled;

        private GameObject overlayObject;
        private SpriteRenderer overlayRenderer;
        private MaterialPropertyBlock materialProps;
        private float playbackTimer;

        private void Awake()
        {
            toggleKeyConfig = Config.Bind("Hotkeys", "ToggleKey", Key.B, "Key used to toggle player sprite replacement.");
            enabledOnStartConfig = Config.Bind("General", "EnabledOnStart", true, "Enable sprite replacement when the plugin starts.");
            framesPerSecondConfig = Config.Bind("Playback", "FPS", 12f, "Animation playback rate in frames per second.");
            pixelsPerUnitConfig = Config.Bind("Sprite", "PixelsPerUnit", 112f, "Pixels per unit used when creating sprites.");
            heightScaleConfig = Config.Bind("Sprite", "HeightScale", 3.0f, "Multiplier applied to match character collider height (normal).");
            climbHeightScaleConfig = Config.Bind("Sprite", "ClimbHeightScale", 6.0f, "Multiplier used when _climbVisualActive is true (wall climb).");
            verticalOffsetConfig = Config.Bind("Sprite", "VerticalOffset", 0.0f, "Vertical world offset added to the anchor.");

            isModEnabled = enabledOnStartConfig.Value;
            materialProps = new MaterialPropertyBlock();

            if (ClimbVisualActiveField == null)
            {
                Logger.LogWarning("Could not find private field '_climbVisualActive' on PlayerStateMachine.");
            }

            LoadAnimationFrames();
            instance = this;
            PatchAfterImages();
            Logger.LogInfo($"CatBoxing initialized with {spriteFrames.Count} frames. Toggle key: {toggleKeyConfig.Value}");
        }

        private void PatchAfterImages()
        {
            try
            {
                MethodInfo original = AccessTools.Method(typeof(PlayerRunTimeEffectManager), "StampSprite");
                MethodInfo prefix = AccessTools.Method(typeof(CatBoxingPlugin), nameof(StampSpritePrefix));
                if (original == null || prefix == null)
                {
                    Logger.LogWarning("Could not find PlayerRunTimeEffectManager.StampSprite; afterimages will not use the cat.");
                    return;
                }

                harmony = new Harmony("com.yuki.inari.catboxing");
                harmony.Patch(original, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                Logger.LogError($"Failed to patch afterimages: {ex}");
            }
        }

        // Parameter names must match PlayerRunTimeEffectManager.StampSprite.
        private static void StampSpritePrefix(
            PlayerRunTimeEffectManager __instance,
            string key,
            ref Sprite sprite,
            ref Vector3 position,
            Quaternion rotation,
            ref Vector3 scale)
        {
            if (instance == null)
            {
                return;
            }

            try
            {
                instance.ApplyCatToStamp(__instance, key, ref sprite, ref position, rotation, ref scale);
            }
            catch (Exception ex)
            {
                instance.Logger.LogError(ex);
            }
        }

        private void ApplyCatToStamp(
            PlayerRunTimeEffectManager manager,
            string key,
            ref Sprite sprite,
            ref Vector3 position,
            Quaternion rotation,
            ref Vector3 scale)
        {
            bool isGhost = key == GhostStampKey;
            bool isDash = key == DashStampKey;
            if ((!isGhost && !isDash) ||
                !isModEnabled ||
                !isReplacing ||
                overlayRenderer == null ||
                sourceRenderer == null ||
                overlayRenderer.sprite == null)
            {
                return;
            }

            // The stamp transform is TRS(position, rotation, scale) * TRS(style.localOffset, identity, style.localScale).
            // Cancel the style's offset/scale so the cat lands exactly where the overlay is drawn.
            Vector2 styleOffset = Vector2.zero;
            Vector2 styleScale = Vector2.one;
            IDictionary styles = EffectStylesField != null ? EffectStylesField.GetValue(manager) as IDictionary : null;
            if (styles != null && styles.Contains(key))
            {
                AfterImageStyle style = styles[key] as AfterImageStyle;
                if (style != null)
                {
                    styleOffset = style.localOffset;
                    styleScale = style.localScale;
                }
            }

            Transform overlayTransform = overlayRenderer.transform;
            Vector3 overlayScale = overlayTransform.localScale;
            Vector3 desiredScale = new Vector3(
                Mathf.Abs(overlayScale.x) * (overlayRenderer.flipX ? -1f : 1f),
                Mathf.Abs(overlayScale.y) * (overlayRenderer.flipY ? -1f : 1f),
                1f
            );

            // Keep the stamp's offset relative to where the player is now (matters for ranged/interpolated stamps).
            Vector3 reference = isDash ? lastColliderCenter : sourceRenderer.transform.position;
            Vector3 desiredPos = overlayTransform.position + (position - reference);
            desiredPos.z = position.z;

            Vector3 newScale = new Vector3(
                desiredScale.x / NonZero(styleScale.x),
                desiredScale.y / NonZero(styleScale.y),
                scale.z
            );
            Vector3 localOffset = new Vector3(newScale.x * styleOffset.x, newScale.y * styleOffset.y, 0f);

            sprite = overlayRenderer.sprite;
            scale = newScale;
            position = desiredPos - rotation * localOffset;
        }

        private static float NonZero(float value)
        {
            return Mathf.Abs(value) < 0.0001f ? 1f : value;
        }

        private void LoadAnimationFrames()
        {
            DisposeAnimationFrames();

            string pluginFolder = Path.GetDirectoryName(Info.Location) ?? string.Empty;
            string framesFolder = Path.Combine(pluginFolder, "frames_12fps");

            if (!Directory.Exists(framesFolder))
            {
                Logger.LogWarning($"Animation folder not found: {framesFolder}");
                return;
            }

            string[] pngFiles = Directory.GetFiles(framesFolder, "*.png", SearchOption.TopDirectoryOnly);
            Array.Sort(pngFiles, StringComparer.OrdinalIgnoreCase);

            float ppu = Mathf.Max(1f, pixelsPerUnitConfig.Value);

            foreach (string pngPath in pngFiles)
            {
                try
                {
                    byte[] rawBytes = File.ReadAllBytes(pngPath);
                    Texture2D texture = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false)
                    {
                        hideFlags = HideFlags.HideAndDontSave,
                        wrapMode = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear
                    };

                    if (!texture.LoadImage(rawBytes, markNonReadable: true))
                    {
                        Destroy(texture);
                        Logger.LogWarning($"Unable to decode image: {pngPath}");
                        continue;
                    }

                    // Anchor at bottom-center so upright sprites align with ground bounds.
                    Sprite frameSprite = Sprite.Create(
                        texture,
                        new Rect(0f, 0f, texture.width, texture.height),
                        new Vector2(0.5f, 0f),
                        ppu,
                        0u,
                        SpriteMeshType.FullRect
                    );
                    frameSprite.hideFlags = HideFlags.HideAndDontSave;
                    spriteFrames.Add(frameSprite);
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed loading frame '{pngPath}': {ex}");
                }
            }
        }

        private void EnsureOverlayRenderer()
        {
            if (overlayObject != null && overlayRenderer != null)
            {
                return;
            }

            overlayObject = new GameObject("CatBoxing_PlayerOverlay")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(overlayObject);
            overlayRenderer = overlayObject.AddComponent<SpriteRenderer>();
            overlayRenderer.enabled = false;
        }

        private void RestoreOriginalSprite()
        {
            if (sourceRenderer != null)
            {
                sourceRenderer.forceRenderingOff = wasSourceHidden;
                sourceRenderer = null;
            }

            if (overlayRenderer != null)
            {
                overlayRenderer.enabled = false;
            }

            isReplacing = false;
            playbackTimer = 0f;
        }

        private void LateUpdate()
        {
            try
            {
                UpdateReplacement();
            }
            catch (Exception ex)
            {
                RestoreOriginalSprite();
                Logger.LogError(ex);
                enabled = false;
            }
        }

        private void UpdateReplacement()
        {
            Keyboard keyboard = Keyboard.current;
            if (Application.isFocused && keyboard != null && toggleKeyConfig.Value != Key.None && keyboard[toggleKeyConfig.Value].wasPressedThisFrame)
            {
                isModEnabled = !isModEnabled;
                Logger.LogInfo($"CatBoxing state: {(isModEnabled ? "Enabled" : "Disabled")}");
            }

            if (!isModEnabled || spriteFrames.Count == 0)
            {
                if (isReplacing)
                {
                    RestoreOriginalSprite();
                }
                return;
            }

            if (!TryGetActiveGameplayPlayer(out PlayerStateMachine player, out SpriteRenderer playerRenderer))
            {
                if (isReplacing)
                {
                    RestoreOriginalSprite();
                }
                return;
            }

            if (!isReplacing)
            {
                if (playerRenderer.forceRenderingOff)
                {
                    return;
                }

                sourceRenderer = playerRenderer;
                wasSourceHidden = playerRenderer.forceRenderingOff;
                EnsureOverlayRenderer();
                playbackTimer = 0f;
                isReplacing = true;
            }

            RenderCatFrame(player, playerRenderer, playbackTimer);
            playbackTimer += Time.unscaledDeltaTime;
        }

        private bool TryGetActiveGameplayPlayer(out PlayerStateMachine player, out SpriteRenderer playerRenderer)
        {
            player = null;
            playerRenderer = null;

            GameManager manager = Singleton<GameManager>.Instance;
            if (manager == null || manager.PlayMode != PlayMode.GameMode)
            {
                return false;
            }

            var sceneTransition = manager.SceneTranslationManager;
            if (sceneTransition == null || sceneTransition.IsLoadingScene || sceneTransition.IsTransitionInProgress)
            {
                return false;
            }

            player = manager.PlayerStateMachine;
            if (player == null ||
                player.Entity == null ||
                player.Entity.IsDead ||
                player.Collision2D == null ||
                player.IsTimelinePlaying ||
                player.IsPresentationActive)
            {
                return false;
            }

            playerRenderer = player.PlayerSpriteRenderer;
            if (playerRenderer == null ||
                !playerRenderer.enabled ||
                !playerRenderer.gameObject.activeInHierarchy ||
                playerRenderer.sprite == null)
            {
                return false;
            }

            if (isReplacing && sourceRenderer != playerRenderer)
            {
                return false;
            }

            return true;
        }

        private static bool IsClimbVisualActive(PlayerStateMachine player)
        {
            if (player == null || ClimbVisualActiveField == null)
            {
                return false;
            }

            object value = ClimbVisualActiveField.GetValue(player);
            return value is bool active && active;
        }

        private void RenderCatFrame(PlayerStateMachine player, SpriteRenderer targetRenderer, float elapsedTime)
        {
            float fps = Mathf.Max(1f, framesPerSecondConfig.Value);
            int index = Mathf.FloorToInt(elapsedTime * fps) % spriteFrames.Count;
            Sprite frame = spriteFrames[index];

            Bounds colliderBounds = player.Collision2D.Collider2D.bounds;
            lastColliderCenter = colliderBounds.center;
            float desiredHeight = Mathf.Max(0.1f, colliderBounds.size.y);
            float baseFrameHeight = Mathf.Max(0.01f, frame.bounds.size.y);

            bool climbFlipped = IsClimbVisualActive(player);

            // Use separate scale while climbing
            float heightMultiplier = climbFlipped
                ? climbHeightScaleConfig.Value
                : heightScaleConfig.Value;

            float scale = (desiredHeight / baseFrameHeight) * heightMultiplier;

            // When flipped vertically with a bottom pivot, align from the top bound so the cat stays within the body.
            float anchorY = climbFlipped
                ? colliderBounds.max.y - verticalOffsetConfig.Value
                : colliderBounds.min.y + verticalOffsetConfig.Value;

            Vector3 anchorPosition = new Vector3(
                colliderBounds.center.x,
                anchorY,
                targetRenderer.transform.position.z
            );

            bool facingLeft = player.GetFaceDirection() < 0;
            bool flipVertical = climbFlipped ? !targetRenderer.flipY : targetRenderer.flipY;

            overlayObject.layer = targetRenderer.gameObject.layer;
            overlayRenderer.sprite = frame;
            overlayRenderer.color = targetRenderer.color;
            overlayRenderer.flipX = facingLeft;
            overlayRenderer.flipY = flipVertical;
            overlayRenderer.sharedMaterial = targetRenderer.sharedMaterial;
            overlayRenderer.maskInteraction = targetRenderer.maskInteraction;
            overlayRenderer.sortingLayerID = targetRenderer.sortingLayerID;
            overlayRenderer.sortingOrder = targetRenderer.sortingOrder;

            targetRenderer.GetPropertyBlock(materialProps);
            overlayRenderer.SetPropertyBlock(materialProps);

            overlayRenderer.transform.SetPositionAndRotation(anchorPosition, Quaternion.identity);
            overlayRenderer.transform.localScale = new Vector3(scale, scale, 1f);
            overlayRenderer.enabled = true;

            targetRenderer.forceRenderingOff = true;
        }

        private void DisposeAnimationFrames()
        {
            for (int i = 0; i < spriteFrames.Count; i++)
            {
                Sprite frame = spriteFrames[i];
                if (frame != null)
                {
                    if (frame.texture != null)
                    {
                        Destroy(frame.texture);
                    }
                    Destroy(frame);
                }
            }
            spriteFrames.Clear();
        }

        private void OnDisable()
        {
            RestoreOriginalSprite();
        }

        private void OnDestroy()
        {
            if (harmony != null)
            {
                harmony.UnpatchSelf();
                harmony = null;
            }
            if (instance == this)
            {
                instance = null;
            }
            RestoreOriginalSprite();
            if (overlayObject != null)
            {
                Destroy(overlayObject);
            }
            DisposeAnimationFrames();
        }
    }
}
