// 头显输入：PICO 手部追踪（每只手取 10 个关节喂给规则层的手势识别）+ 眼动（合成眼位姿，无效 / 闭眼时退回头部朝向）。
// 关节和眼位姿都在追踪空间，用 XR Origin 转到世界坐标，再转成规则坐标（x 取反）。
// 臂长：首次进入时双臂前伸 1.5 秒校准（ArmCalibrator），结果存进存档；没校准前用默认臂长。
using System.Collections.Generic;
using Bang.Logic;
using ByteDance.PICO.XR;
using UnityEngine;

namespace Bang.Play.Input
{
    public class PicoInput : PlayerInputSource
    {
        public Camera cam;
        [Tooltip("追踪空间原点（XR Origin）")] public Transform trackingOrigin;
        [Tooltip("眼动视线平滑（秒）：眼跳很快，稍微平滑一点准星不抖，又不至于拖")] public float gazeSmoothing = 0.035f;

        public double armLen = -1;                    // < 0 用默认臂长
        public ArmCalibrator calibrator;              // 非空时正在校准
        public bool HandsTracked { get; private set; }
        public bool EyeTracked { get; private set; }
        /// <summary>当前是否处于手柄输入模式（用于提示用户放下手柄切回手势交互）。</summary>
        public bool IsControllerMode { get; private set; }

        readonly HandGesture _left = new("left"), _right = new("right");
        readonly Dictionary<string, HandOut> _out = new();
        readonly Dictionary<string, Joints> _joints = new();
        readonly Dictionary<string, (Vector3 grip, Vector3 fwd, Vector3 up)> _pose = new();
        readonly Joints _jointsBufL = new(), _jointsBufR = new();
        readonly Head _headBuf = new();
        readonly GazeRay _gazeRayBuf = new();
        readonly Hands _handsBuf = new();
        readonly FrameInput _frameBuf = new();
        HandJointLocations _locs = new() { jointLocations = new HandJointLocation[(int)HandJoint.JointMax] };
        HandAimState _aimState;
        EyeTrackingData _eye = new() { eyeDatas = new PerEyeData[(int)PerEyeUsage.EyeCount] };
        bool _eyeStarted;
        int _eyeRetries;
        float _eyeNextRetryT;
        Ray _gaze; Vector3 _gazeDir;

        // 冻结帧检测与弱手指缓存（缓解侧向遮挡导致手枪闪烁消失）
        Vector3 _lastWristL, _lastWristR;
        int _freezeL, _freezeR;
        readonly Vector3[] _lastAuxL = new Vector3[4], _lastAuxR = new Vector3[4];
        bool _hasAuxL, _hasAuxR;

        public override Ray GazeWorld => _gaze;

        void Start()
        {
            if (!cam) cam = Camera.main;
            if (!trackingOrigin && cam) trackingOrigin = cam.transform.parent;
            _frameBuf.head = _headBuf; _frameBuf.gaze = _gazeRayBuf; _frameBuf.hands = _handsBuf;
        }

        void OnApplicationPause(bool paused)
        {
            if (paused) StopEye();
            else { _eyeRetries = 0; _eyeNextRetryT = 0f; }
        }

        void OnApplicationFocus(bool focus)
        {
            if (focus && !_eyeStarted) { _eyeRetries = 0; _eyeNextRetryT = 0f; }
        }

        void OnDisable() => StopEye();

        void StopEye()
        {
            if (_eyeStarted) { var stop = new EyeTrackingStopInfo(); PXR_MotionTracking.StopEyeTracking(ref stop); _eyeStarted = false; }
        }

        Vector3 ToWorld(Vector3 trackingPos) => trackingOrigin ? trackingOrigin.TransformPoint(trackingPos) : trackingPos;

        Joints ReadHand(HandType type, string side, out bool sysPinch)
        {
            sysPinch = false;
            if (!PXR_HandTracking.GetJointLocations(type, ref _locs) || _locs.isActive == 0 || _locs.jointLocations == null) return null;
            const ulong need = (ulong)HandLocationStatus.PositionValid;
            Vector3 P(HandJoint j, out bool ok)
            {
                var l = _locs.jointLocations[(int)j]; ok = ((ulong)l.locationStatus & need) != 0;
                return ToWorld(l.pose.Position.ToVector3());
            }
            bool a, b, c, d, e, f, g, h, i, k;
            var wrist = P(HandJoint.JointWrist, out a); var thumb = P(HandJoint.JointThumbTip, out b);
            var it = P(HandJoint.JointIndexTip, out c); var ip = P(HandJoint.JointIndexProximal, out d);
            var mt = P(HandJoint.JointMiddleTip, out e); var mp = P(HandJoint.JointMiddleProximal, out f);
            var rt = P(HandJoint.JointRingTip, out g); var rp = P(HandJoint.JointRingProximal, out h);
            var pt = P(HandJoint.JointLittleTip, out i); var pp = P(HandJoint.JointLittleProximal, out k);
            // 核心 6 关节（腕、拇指、食指、中指）有效即视为追踪正常；无名指/小指偶发遮挡时沿用缓存
            if (!(a && b && c && d && e && f)) return null;

            // 冻结帧检测：手腕坐标连续多帧丝毫不动说明追踪已僵死离场
            bool isLeft = type == HandType.HandLeft;
            ref var lastW = ref (isLeft ? ref _lastWristL : ref _lastWristR);
            ref var freeze = ref (isLeft ? ref _freezeL : ref _freezeR);
            if ((wrist - lastW).sqrMagnitude < 1e-10f)
            {
                if (++freeze >= 12) return null;
            }
            else { lastW = wrist; freeze = 0; }

            var aux = isLeft ? _lastAuxL : _lastAuxR;
            ref bool hasAux = ref (isLeft ? ref _hasAuxL : ref _hasAuxR);
            if (!g) rt = hasAux ? aux[0] : wrist; else aux[0] = rt;
            if (!h) rp = hasAux ? aux[1] : wrist; else aux[1] = rp;
            if (!i) pt = hasAux ? aux[2] : wrist; else aux[2] = pt;
            if (!k) pp = hasAux ? aux[3] : wrist; else aux[3] = pp;
            if (g && h && i && k) hasAux = true;

            if (PXR_HandTracking.GetAimState(type, ref _aimState))
                sysPinch = (_aimState.aimStatus & HandAimStatus.AimIndexPinching) != 0;

            // 枪的位姿：握把顶部在食指根和手腕之间，枪口朝食指方向，“上”= 拇指一侧
            var fwd = (it - ip).normalized; if (fwd.sqrMagnitude < 0.5f) fwd = (ip - wrist).normalized;
            var up = Vector3.ProjectOnPlane(thumb - ip, fwd).normalized; if (up.sqrMagnitude < 0.5f) up = Vector3.up;
            _pose[side] = (Vector3.Lerp(wrist, ip, 0.75f) - up * 0.012f, fwd, up);

            var buf = isLeft ? _jointsBufL : _jointsBufR;
            buf.wrist = LogicSpace.ToLogic(wrist); buf.thumbTip = LogicSpace.ToLogic(thumb);
            buf.indexTip = LogicSpace.ToLogic(it); buf.indexProx = LogicSpace.ToLogic(ip);
            buf.middleTip = LogicSpace.ToLogic(mt); buf.middleProx = LogicSpace.ToLogic(mp);
            buf.ringTip = LogicSpace.ToLogic(rt); buf.ringProx = LogicSpace.ToLogic(rp);
            buf.pinkyTip = LogicSpace.ToLogic(pt); buf.pinkyProx = LogicSpace.ToLogic(pp);
            return buf;
        }

        bool ReadEye(out Ray ray)
        {
            ray = default;
            if (!_eyeStarted)
            {
                if (_eyeRetries >= 8 || Time.unscaledTime < _eyeNextRetryT) return false;
                _eyeRetries++;
                _eyeNextRetryT = Time.unscaledTime + 2f;
                var start = new EyeTrackingStartInfo { needCalibration = 0, mode = EyeTrackingMode.PXR_ETM_BOTH };
                _eyeStarted = PXR_MotionTracking.StartEyeTracking(ref start) == 0;
            }
            if (!_eyeStarted) return false;
            var info = new EyeTrackingDataGetInfo { displayTime = 0, flags = EyeTrackingDataGetFlags.PXR_EYE_POSITION | EyeTrackingDataGetFlags.PXR_EYE_ORIENTATION };
            if (PXR_MotionTracking.GetEyeTrackingData(ref info, ref _eye) != 0 || _eye.eyeDatas == null) return false;
            var cmb = _eye.eyeDatas[(int)PerEyeUsage.Combined];
            if (cmb.isPoseValid == 0) return false;
            if (cmb.isOpennessValid != 0 && cmb.openness < 0.2f) return false;            // 闭眼 / 眨眼：这一帧不用眼动
            var o = new Vector3(cmb.pose.position.x, cmb.pose.position.y, -cmb.pose.position.z);
            var q = new Quaternion(cmb.pose.orientation.x, cmb.pose.orientation.y, -cmb.pose.orientation.z, -cmb.pose.orientation.w);
            if (float.IsNaN(o.x) || float.IsNaN(q.x) || float.IsNaN(q.w)) return false;
            var origin = ToWorld(o);
            var dir = trackingOrigin ? trackingOrigin.TransformDirection(q * Vector3.forward) : q * Vector3.forward;
            if (dir.sqrMagnitude < 1e-4f || float.IsNaN(dir.x)) return false;
            ray = new Ray(origin, dir.normalized);
            return true;
        }

        public override FrameInput Poll(float dt)
        {
            if (!cam) cam = Camera.main;
            var ct = cam.transform;
            _headBuf.pos = LogicSpace.ToLogic(ct.position);
            _headBuf.fwd = LogicSpace.ToLogic(ct.forward);

            var activeDev = PXR_HandTracking.GetActiveInputDevice();
            IsControllerMode = activeDev == ActiveInputDevice.ControllerActive;
            bool handsActive = activeDev == ActiveInputDevice.HandTrackingActive;
            bool pinchL = false, pinchR = false;
            var jl = handsActive ? ReadHand(HandType.HandLeft, "left", out pinchL) : null;
            var jr = handsActive ? ReadHand(HandType.HandRight, "right", out pinchR) : null;
            HandsTracked = jl != null || jr != null;
            if (calibrator != null)
            {
                armLen = calibrator.Update(dt, _headBuf, jl, jr);
                if (calibrator.done) calibrator = null;
            }
            _joints["left"] = jl; _joints["right"] = jr;
            var outL = _left.Update(dt, jl, _headBuf, armLen, pinchL);
            var outR = _right.Update(dt, jr, _headBuf, armLen, pinchR);
            _out["left"] = outL; _out["right"] = outR;

            // 视线：眼动优先，平滑一点；无效时用头部朝向
            EyeTracked = ReadEye(out var eye);
            var target = EyeTracked ? eye : new Ray(ct.position, ct.forward);
            float k = 1f - Mathf.Exp(-dt / Mathf.Max(0.001f, gazeSmoothing));
            _gazeDir = _gazeDir == Vector3.zero ? target.direction : Vector3.Slerp(_gazeDir, target.direction, k);
            if (_gazeDir.sqrMagnitude < 1e-4f) _gazeDir = ct.forward;
            _gaze = new Ray(target.origin, _gazeDir.normalized);

            _gazeRayBuf.origin = LogicSpace.ToLogic(_gaze.origin);
            _gazeRayBuf.dir = LogicSpace.ToLogic(_gaze.direction);
            _handsBuf.left = outL; _handsBuf.right = outR;
            _frameBuf.head = _headBuf; _frameBuf.gaze = _gazeRayBuf; _frameBuf.hands = _handsBuf;
            return _frameBuf;
        }

        // 枪的常驻：第一次比出手指枪确认后枪就一直在——手在视野里跟着手走；手离开视野（放下、背到身后）时
        // 停在相对头部的最后位置，不消失；开火仍然要手伸出来被识别到（规则层只认被追踪的手）。
        readonly Dictionary<string, bool> _gunSeen = new();
        readonly Dictionary<string, (Vector3 p, Quaternion r)> _gunLocal = new();

        public override bool GunPose(string side, out Vector3 pos, out Quaternion rot)
        {
            pos = default; rot = Quaternion.identity;
            if (side == "left" && !dual) return false;
            var head = cam ? cam.transform : null;
            _out.TryGetValue(side, out var o);
            bool tracked = o != null && o.tracked && _pose.ContainsKey(side) && _joints.TryGetValue(side, out var jj) && jj != null;
            if (o != null && o.state == "gun") _gunSeen[side] = true;
            if (!_gunSeen.TryGetValue(side, out var seen) || !seen) return false;
            if (tracked && (o.state == "shield" || o.state == "binoc")) return false;   // 这只手在举盾 / 用望远镜：枪先收起来
            if (tracked)
            {
                var p = _pose[side];
                var fwd = o.dir != null && o.state == "gun" ? LogicSpace.ToUnity(o.dir).normalized : p.fwd;   // 持枪时枪口和规则层的瞄准方向一致
                rot = Quaternion.LookRotation(fwd, p.up);
                pos = p.grip;
                if (head) _gunLocal[side] = (head.InverseTransformPoint(pos), Quaternion.Inverse(head.rotation) * rot);
                return true;
            }
            if (head && _gunLocal.TryGetValue(side, out var l)) { pos = head.TransformPoint(l.p); rot = head.rotation * l.r; return true; }
            return false;
        }

        /// <summary>开始臂长校准（双臂向前伸直 1.5 秒）。</summary>
        public void BeginCalibration() => calibrator = new ArmCalibrator();
    }
}
