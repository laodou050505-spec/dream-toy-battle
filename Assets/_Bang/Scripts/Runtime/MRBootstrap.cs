// MR 启动：头显上开启 PICO 视频透视（相机清屏为全透明，真实房间就是背景），追踪原点设为地面。
// 应用从后台恢复时 PICO 会关掉透视，需要重新打开。编辑器里不做任何事（用预览客厅代替真实房间）。
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace Bang
{
    public class MRBootstrap : MonoBehaviour
    {
        public static MRBootstrap Instance { get; private set; }
        /// <summary>对齐完成（界面锚点、HUD 要跟着重新摆）。</summary>
        public static event System.Action Aligned;
        public Camera cam;
        bool _aligned;
        void Awake() => Instance = this;

        /// <summary>
        /// 对齐游戏空间：规则层假定玩家站在原点、面朝 −Z，门在正前方 3.2 米。PICO 开机时追踪原点的朝向不一定是玩家面朝的方向，
        /// 所以把 XR Origin 旋转 / 平移，使玩家此刻的头正好在原点上方、面朝 −Z（地面高度不变）。开局和每次开章都对齐一次。
        /// </summary>
        public void AlignPlayArea()
        {
            if (!cam || !XRSettings.isDeviceActive) return;
            var origin = transform;
            var lp = origin.InverseTransformPoint(cam.transform.position);
            var lf = Quaternion.Inverse(origin.rotation) * cam.transform.forward; lf.y = 0;
            if (lf.sqrMagnitude < 1e-4f) return;
            float lyaw = Mathf.Atan2(lf.x, lf.z) * Mathf.Rad2Deg;
            var rot = Quaternion.Euler(0, 180f - lyaw, 0);
            origin.rotation = rot;
            var p = new Vector3(0, lp.y, 0) - rot * lp;
            origin.position = new Vector3(p.x, 0, p.z);
            _aligned = true;
            Aligned?.Invoke();
        }
        public bool passthrough = true;
        float _retry, _elapsed;
        bool _floorSet, _passthroughApplied, _rateLocked;
        readonly List<XRInputSubsystem> _subs = new();
        readonly HashSet<XRInputSubsystem> _boundSubs = new();

        void Start() => Apply(false);

        void OnApplicationPause(bool paused) { if (!paused) Apply(true); }
        void OnApplicationFocus(bool focus) { if (focus) Apply(true); }

        void OnDestroy()
        {
            foreach (var s in _boundSubs)
                if (s != null) s.trackingOriginUpdated -= OnTrackingOriginUpdated;
            _boundSubs.Clear();
        }

        void OnTrackingOriginUpdated(XRInputSubsystem sub)
        {
            // 系统回中或追踪原点变更时重新对齐游玩区
            if (XRSettings.isDeviceActive && cam) AlignPlayArea();
        }

        void Apply(bool forceCycle)
        {
            if (Application.isEditor || !XRSettings.isDeviceActive) return;
            if (!_rateLocked)
            {
                // 锁定 72Hz 满帧，防止 90Hz 波动触发半帧 45fps 卡顿
                ByteDance.PICO.XR.PXR_Plugin.System.UPxr_SetSystemDisplayFrequency(72f);
                _rateLocked = true;
            }
            if (passthrough)
            {
                // 后台恢复时先关后开并直调底层接口，避免 PICO 透视黑屏
                if (forceCycle) ByteDance.PICO.XR.PXR_Manager.EnableVideoSeeThrough = false;
                ByteDance.PICO.XR.PXR_Manager.EnableVideoSeeThrough = true;
                ByteDance.PICO.XR.PXR_Plugin.Boundary.UPxr_SetSeeThroughBackground(true);
                if (cam) { cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0, 0, 0, 0); }
                _passthroughApplied = true;
            }
        }

        void Update()
        {
            if (!XRSettings.isDeviceActive) return;
            _elapsed += Time.unscaledDeltaTime;
            if (!_passthroughApplied) Apply(false);

            if (!_floorSet)
            {
                _retry -= Time.unscaledDeltaTime;
                if (_retry <= 0)
                {
                    _retry = 0.5f;
                    _subs.Clear();
                    SubsystemManager.GetSubsystems(_subs);
                    for (int i = 0; i < _subs.Count; i++)
                    {
                        var s = _subs[i];
                        if (_boundSubs.Add(s)) s.trackingOriginUpdated += OnTrackingOriginUpdated;
                        if ((s.GetSupportedTrackingOriginModes() & TrackingOriginModeFlags.Floor) != 0)
                            _floorSet |= s.TrySetTrackingOriginMode(TrackingOriginModeFlags.Floor);
                    }
                }
            }

            // 等待地面原点生效（或超时 2 秒兜底）且头显已获取有效姿态后再对齐
            if (!_aligned && (_floorSet || _elapsed > 2f) && cam && cam.transform.localPosition.sqrMagnitude > 0.01f)
                AlignPlayArea();
        }
    }
}
