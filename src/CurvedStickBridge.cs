// CurvedStickBridge.cs - zero-dependency runtime reflection bridge to oomtm450PuckMod_CurvedStick.
//
// Keeps CompetitiveAdjustments compilable and runnable even when CurvedStick.dll is absent or
// loaded in any order. On servers where both mods are active, this reads and writes CurvedStick's
// own ClientConfig and invokes its own NHL/goalie limit checks and network sync.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace DashFallMod.Client
{
    internal static class CurvedStickBridge
    {
        internal struct CurveSnapshot
        {
            public int HeelCurve;
            public int MiddleCurve;
            public int ToeCurve;
            public int TipCurve;
            public int GoalieHeelCurve;
            public int GoalieMiddleCurve;
            public int GoalieToeCurve;
            public int BladeLength;
        }

        internal struct CurveLimits
        {
            public int HeelMin, HeelMax;
            public int MiddleMin, MiddleMax;
            public int ToeMin, ToeMax;
            public int TipMin, TipMax;
            public int BladeLengthMin, BladeLengthMax;
            public float[] JointPositions;
        }

        internal struct CurveEvaluation
        {
            public CurveSnapshot Legal;
            public float[] LegalSkaterF;
            public float[] RawSkaterF;
            public float[] LegalGoalieF;
            public float[] RawGoalieF;
            public bool SkaterScaled;
            public bool GoalieScaled;
        }

        private const BindingFlags ANY_STATIC = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags ANY_INSTANCE = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static bool _resolved;
        private static Type _curvedStickType;
        private static Type _clientConfigType;

        // CurvedStick static members
        private static PropertyInfo _piClientConfig;
        private static FieldInfo _fiServerHasResponded;
        private static MethodInfo _miSendNewCurvedStickValues;
        private static MethodInfo _miIsLocalPlayerGoalie;
        private static MethodInfo _miSetCurvedStick;

        // ClientConfig instance members
        private static PropertyInfo _piHeel, _piMiddle, _piToe, _piTip;
        private static PropertyInfo _piGoalieHeel, _piGoalieMiddle, _piGoalieToe;
        private static PropertyInfo _piBladeLength;
        private static PropertyInfo _piHeelF, _piMiddleF, _piToeF, _piTipF;
        private static MethodInfo _miCheckCurveValues;
        private static MethodInfo _miCheckGoalieCurveValues;
        private static MethodInfo _miGetGoalieCurve;
        private static MethodInfo _miSave;

        private static CurveLimits _limits;

        /// <summary>True once oomtm450PuckMod_CurvedStick is loaded and its live ClientConfig is accessible.</summary>
        public static bool IsAvailable => EnsureResolved() && GetLiveConfigObject() != null;

        /// <summary>False on a Curved Stick from before goalie sticks had a curve of their own.
        /// The three goalie values are then neither read nor written, so the tab says so instead
        /// of offering sliders that do nothing.</summary>
        public static bool SupportsGoalieCurve =>
            EnsureResolved() && _piGoalieHeel != null && _piGoalieMiddle != null && _piGoalieToe != null;

        /// <summary>False on a Curved Stick from before the blade length was a player setting.</summary>
        public static bool SupportsBladeLength => EnsureResolved() && _piBladeLength != null;

        /// <summary>False on a Curved Stick from before curves were held to a depth limit (up to
        /// 0.5.0), where CheckCurveValues only clamps each value and reports nothing. The tab
        /// then has no limit to show a curve as being within.</summary>
        public static bool SupportsCurveLimit =>
            EnsureResolved() && _miCheckCurveValues != null && _miCheckCurveValues.ReturnType == typeof(bool);

        public static CurveLimits Limits
        {
            get
            {
                EnsureResolved();
                return _limits;
            }
        }

        private static bool EnsureResolved()
        {
            if (_resolved) return true;

            try
            {
                Assembly curvedAsm = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = asm.GetType("oomtm450PuckMod_CurvedStick.CurvedStick", throwOnError: false);
                    if (t != null)
                    {
                        _curvedStickType = t;
                        curvedAsm = asm;
                        break;
                    }
                }

                if (_curvedStickType == null || curvedAsm == null)
                    return false;

                _clientConfigType = curvedAsm.GetType("oomtm450PuckMod_CurvedStick.Configs.ClientConfig", throwOnError: false);
                if (_clientConfigType == null)
                    return false;

                _piClientConfig = _curvedStickType.GetProperty("ClientConfig", ANY_STATIC);
                _fiServerHasResponded = _curvedStickType.GetField("_serverHasResponded", ANY_STATIC);
                _miSendNewCurvedStickValues = _curvedStickType.GetMethod("SendNewCurvedStickValues", ANY_STATIC, null, Type.EmptyTypes, null);
                _miIsLocalPlayerGoalie = _curvedStickType.GetMethod("IsLocalPlayerGoalie", ANY_STATIC, null, Type.EmptyTypes, null);

                // Find SetCurvedStick(Player, ClientConfig) without hard-referencing Player if not needed.
                foreach (var m in _curvedStickType.GetMethods(ANY_STATIC))
                {
                    if (m.Name != "SetCurvedStick") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 2 && ps[1].ParameterType == _clientConfigType)
                    {
                        _miSetCurvedStick = m;
                        break;
                    }
                }

                _piHeel = _clientConfigType.GetProperty("HeelCurve", ANY_INSTANCE);
                _piMiddle = _clientConfigType.GetProperty("MiddleCurve", ANY_INSTANCE);
                _piToe = _clientConfigType.GetProperty("ToeCurve", ANY_INSTANCE);
                _piTip = _clientConfigType.GetProperty("TipCurve", ANY_INSTANCE);
                _piGoalieHeel = _clientConfigType.GetProperty("GoalieHeelCurve", ANY_INSTANCE);
                _piGoalieMiddle = _clientConfigType.GetProperty("GoalieMiddleCurve", ANY_INSTANCE);
                _piGoalieToe = _clientConfigType.GetProperty("GoalieToeCurve", ANY_INSTANCE);
                _piBladeLength = _clientConfigType.GetProperty("BladeLength", ANY_INSTANCE);

                _piHeelF = _clientConfigType.GetProperty("HeelCurveF", ANY_INSTANCE);
                _piMiddleF = _clientConfigType.GetProperty("MiddleCurveF", ANY_INSTANCE);
                _piToeF = _clientConfigType.GetProperty("ToeCurveF", ANY_INSTANCE);
                _piTipF = _clientConfigType.GetProperty("TipCurveF", ANY_INSTANCE);

                _miCheckCurveValues = _clientConfigType.GetMethod("CheckCurveValues", ANY_INSTANCE, null, Type.EmptyTypes, null);
                _miCheckGoalieCurveValues = _clientConfigType.GetMethod("CheckGoalieCurveValues", ANY_INSTANCE, null, Type.EmptyTypes, null);
                _miGetGoalieCurve = _clientConfigType.GetMethod("GetGoalieCurve", ANY_INSTANCE, null, Type.EmptyTypes, null);
                _miSave = _clientConfigType.GetMethod("Save", ANY_INSTANCE, null, Type.EmptyTypes, null);

                if (_piClientConfig == null || _piHeel == null || _piMiddle == null || _piToe == null || _piTip == null)
                    return false;

                _limits = new CurveLimits
                {
                    HeelMin = ReadIntConst(_clientConfigType, "HEEL_MIN", -100),
                    HeelMax = ReadIntConst(_clientConfigType, "HEEL_MAX", 100),
                    MiddleMin = ReadIntConst(_clientConfigType, "MIDDLE_MIN", -100),
                    MiddleMax = ReadIntConst(_clientConfigType, "MIDDLE_MAX", 100),
                    ToeMin = ReadIntConst(_clientConfigType, "TOE_MIN", -100),
                    ToeMax = ReadIntConst(_clientConfigType, "TOE_MAX", 100),
                    TipMin = ReadIntConst(_clientConfigType, "TIP_MIN", -100),
                    TipMax = ReadIntConst(_clientConfigType, "TIP_MAX", 100),
                    BladeLengthMin = ReadIntConst(_clientConfigType, "BLADE_LENGTH_MIN", 0),
                    BladeLengthMax = ReadIntConst(_clientConfigType, "BLADE_LENGTH_MAX", 50),
                    JointPositions = ReadFloatArrayConst(_clientConfigType, "JOINT_POSITIONS"),
                };

                _resolved = true;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // The local player, straight from the game. This used to be a second layer of
        // reflection (PlayerRegistry.LocalPlayer and Player.Handedness looked up by name), which
        // failed silently on a build where either is spelled differently: the preview then
        // always opened left-handed and the Practice preview never ran. The rest of this mod
        // already compiles against these two members, so a rename now breaks the build instead.
        private static Player GetLocalPlayer()
        {
            try
            {
                Player local = PlayerRegistry.LocalPlayer;
                return local ? local : null;
            }
            catch { return null; }
        }

        private static object GetLiveConfigObject()
        {
            if (!_resolved || _piClientConfig == null) return null;
            try { return _piClientConfig.GetValue(null, null); } catch { return null; }
        }

        public static bool IsLocalPlayerGoalie()
        {
            if (!EnsureResolved() || _miIsLocalPlayerGoalie == null) return false;
            try { return (bool)_miIsLocalPlayerGoalie.Invoke(null, null); } catch { return false; }
        }

        public static bool IsLocalPlayerRightHanded()
        {
            try
            {
                Player local = GetLocalPlayer();
                return local != null && local.Handedness == PlayerHandedness.Right;
            }
            catch { return false; }
        }

        public static CurveSnapshot ReadCurrent()
        {
            var obj = GetLiveConfigObject();
            if (obj == null) return default;
            return ReadSnapshot(obj);
        }

        /// <summary>
        /// Evaluates a candidate curve against CurvedStick's own NHL/goalie depth limit checks
        /// without mutating the live config.
        /// </summary>
        public static CurveEvaluation Evaluate(CurveSnapshot raw)
        {
            // The blade starts out as the curve that was asked for, and each step below only
            // replaces that with something better. It used to start out as zeros, with every
            // step inside one try block, so anything going wrong in any of them left a straight
            // blade that never moved while the status line and SAVE & APPLY carried on working.
            var eval = new CurveEvaluation
            {
                Legal = raw,
                RawSkaterF = new float[]
                {
                    raw.HeelCurve / CURVE_UNITS, raw.MiddleCurve / CURVE_UNITS,
                    raw.ToeCurve / CURVE_UNITS, raw.TipCurve / CURVE_UNITS,
                },
                RawGoalieF = new float[]
                {
                    raw.GoalieHeelCurve / CURVE_UNITS, raw.GoalieMiddleCurve / CURVE_UNITS,
                    raw.GoalieToeCurve / CURVE_UNITS,
                },
            };
            eval.LegalSkaterF = (float[])eval.RawSkaterF.Clone();
            eval.LegalGoalieF = (float[])eval.RawGoalieF.Clone();

            if (!EnsureResolved()) return eval;

            // 1. The curve as asked for, through Curved Stick's own int-to-angle conversion.
            try
            {
                eval.RawSkaterF = ReadSkaterFloats(CreateConfigObject(raw));
                eval.RawGoalieF = ReadRequestedGoalieFloats(raw);
                eval.LegalSkaterF = (float[])eval.RawSkaterF.Clone();
                eval.LegalGoalieF = (float[])eval.RawGoalieF.Clone();
            }
            catch (Exception e) { WarnOnce("reading the requested curve", e); }

            // 2. The skater curve after Curved Stick's own limits.
            object legalObj = null;
            try
            {
                legalObj = CreateConfigObject(raw);
                eval.SkaterScaled = InvokeLimitCheck(_miCheckCurveValues, legalObj);
                eval.Legal = ReadSnapshot(legalObj);
                eval.LegalSkaterF = ReadSkaterFloats(legalObj);
            }
            catch (Exception e) { WarnOnce("checking the skater curve", e); }

            // 3. The goalie curve after its limits. A Curved Stick from before goalie curves has
            // none of this, and the goalie blade stays as asked for.
            try
            {
                if (legalObj != null && SupportsGoalieCurve)
                {
                    eval.GoalieScaled = InvokeLimitCheck(_miCheckGoalieCurveValues, legalObj);
                    eval.Legal = ReadSnapshot(legalObj);
                    if (_miGetGoalieCurve != null) eval.LegalGoalieF = ReadGoalieFloats(legalObj);
                }
            }
            catch (Exception e) { WarnOnce("checking the goalie curve", e); }

            return eval;
        }

        // Curved Stick's curve values are thousandths of the number its rig turns a joint by
        // (HeelCurveF is HeelCurve / 1000f in every version). Only used where its own
        // conversion cannot be read.
        private const float CURVE_UNITS = 1000f;

        /// <summary>
        /// Runs one of Curved Stick's limit checks and says whether it lowered the curve.
        ///
        /// Not a plain cast of the result to bool. Up to Curved Stick 0.5.0 CheckCurveValues only
        /// clamps and returns nothing; the depth limit, and the bool that reports it, came after.
        /// Invoke gives null for a method that returns nothing, and casting that to bool throws,
        /// which is what froze the drawing for every player on one of those versions.
        /// </summary>
        private static bool InvokeLimitCheck(MethodInfo check, object cfg)
        {
            if (check == null) return false;
            return check.Invoke(cfg, null) is bool lowered && lowered;
        }

        private static bool _warned;

        // One line per session, so a preview that falls back is never silent again but a broken
        // lookup does not write to the log on every slider tick either.
        private static void WarnOnce(string what, Exception e)
        {
            if (_warned) return;
            _warned = true;
            Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            Debug.LogWarning("[COMPADJUST] Curve tab: " + what + " failed, the preview shows the curve as asked for. "
                + inner.GetType().Name + ": " + inner.Message);
        }

        /// <summary>
        /// Writes legal values into CurvedStick.ClientConfig, saves to disk, and syncs to the server
        /// (or previews locally in Practice / Host mode).
        /// </summary>
        public static string Apply(CurveSnapshot requested, out CurveSnapshot applied)
        {
            var eval = Evaluate(requested);
            applied = eval.Legal;

            object live = GetLiveConfigObject();
            if (live == null)
                return "Curved Stick config is not available.";

            try
            {
                WriteSnapshot(live, applied);

                var nm = Unity.Netcode.NetworkManager.Singleton;
                bool isConnected = nm != null && nm.IsConnectedClient;
                bool isLocalHost = nm == null || nm.IsServer || !isConnected;
                bool serverResponded = _fiServerHasResponded != null && (bool)_fiServerHasResponded.GetValue(null);

                if (isConnected && serverResponded && _miSendNewCurvedStickValues != null)
                {
                    // Values are already pre-clamped, so SendNewCurvedStickValues saves & syncs without chat spam.
                    _miSendNewCurvedStickValues.Invoke(null, null);
                    return "Applied and synced to server.";
                }

                if (_miSave != null)
                    _miSave.Invoke(live, null);

                if (isLocalHost)
                {
                    Player localPlayer = GetLocalPlayer();
                    if (_miSetCurvedStick != null && localPlayer != null)
                    {
                        _miSetCurvedStick.Invoke(null, new object[] { localPlayer, live });
                        return "Applied locally (Practice / Host preview).";
                    }
                    return "Saved. Spawn on the ice to preview the 3D stick.";
                }

                return "Saved (this server is not running Curved Stick).";
            }
            catch (Exception e)
            {
                return "Apply failed: " + e.Message;
            }
        }

        private static object CreateConfigObject(CurveSnapshot s)
        {
            object obj = Activator.CreateInstance(_clientConfigType);
            WriteSnapshot(obj, s);
            return obj;
        }

        private static CurveSnapshot ReadSnapshot(object cfg)
        {
            return new CurveSnapshot
            {
                HeelCurve = GetInt(cfg, _piHeel),
                MiddleCurve = GetInt(cfg, _piMiddle),
                ToeCurve = GetInt(cfg, _piToe),
                TipCurve = GetInt(cfg, _piTip),
                GoalieHeelCurve = GetInt(cfg, _piGoalieHeel),
                GoalieMiddleCurve = GetInt(cfg, _piGoalieMiddle),
                GoalieToeCurve = GetInt(cfg, _piGoalieToe),
                BladeLength = GetInt(cfg, _piBladeLength),
            };
        }

        private static void WriteSnapshot(object cfg, CurveSnapshot s)
        {
            SetInt(cfg, _piHeel, s.HeelCurve);
            SetInt(cfg, _piMiddle, s.MiddleCurve);
            SetInt(cfg, _piToe, s.ToeCurve);
            SetInt(cfg, _piTip, s.TipCurve);
            SetInt(cfg, _piGoalieHeel, s.GoalieHeelCurve);
            SetInt(cfg, _piGoalieMiddle, s.GoalieMiddleCurve);
            SetInt(cfg, _piGoalieToe, s.GoalieToeCurve);
            SetInt(cfg, _piBladeLength, s.BladeLength);
        }

        private static float[] ReadSkaterFloats(object cfg)
        {
            return new float[]
            {
                GetCurveF(cfg, _piHeelF, _piHeel),
                GetCurveF(cfg, _piMiddleF, _piMiddle),
                GetCurveF(cfg, _piToeF, _piToe),
                GetCurveF(cfg, _piTipF, _piTip),
            };
        }

        private static float[] ReadGoalieFloats(object cfg)
        {
            object goalieCfg = _miGetGoalieCurve != null ? _miGetGoalieCurve.Invoke(cfg, null) : null;
            if (goalieCfg == null) return new float[3];
            return new float[]
            {
                GetCurveF(goalieCfg, _piHeelF, _piHeel),
                GetCurveF(goalieCfg, _piMiddleF, _piMiddle),
                GetCurveF(goalieCfg, _piToeF, _piToe),
            };
        }

        // The goalie curve as it was asked for. Not read through GetGoalieCurve like the legal
        // one: that returns a copy Curved Stick has already clamped and depth-limited, so the
        // dashed "requested" spine was drawn exactly on top of the legal blade and an over-limit
        // goalie curve never showed. The three values are put where the skater ones go on a
        // scratch config instead, so the int-to-angle conversion is still Curved Stick's own.
        private static float[] ReadRequestedGoalieFloats(CurveSnapshot s)
        {
            object scratch = Activator.CreateInstance(_clientConfigType);
            SetInt(scratch, _piHeel, s.GoalieHeelCurve);
            SetInt(scratch, _piMiddle, s.GoalieMiddleCurve);
            SetInt(scratch, _piToe, s.GoalieToeCurve);
            return new float[]
            {
                GetCurveF(scratch, _piHeelF, _piHeel),
                GetCurveF(scratch, _piMiddleF, _piMiddle),
                GetCurveF(scratch, _piToeF, _piToe),
            };
        }

        private static int GetInt(object obj, PropertyInfo pi) => pi != null ? (int)pi.GetValue(obj, null) : 0;
        private static void SetInt(object obj, PropertyInfo pi, int val) { if (pi != null && pi.CanWrite) pi.SetValue(obj, val, null); }
        private static float GetFloat(object obj, PropertyInfo pi) => pi != null ? (float)pi.GetValue(obj, null) : 0f;

        // The angle form of one curve value: Curved Stick's own property where it has one, the
        // same division where it does not, so a missing property cannot flatten the drawing.
        private static float GetCurveF(object obj, PropertyInfo piF, PropertyInfo piInt)
            => piF != null ? (float)piF.GetValue(obj, null) : GetInt(obj, piInt) / CURVE_UNITS;

        private static int ReadIntConst(Type t, string name, int fallback)
        {
            var fi = t.GetField(name, ANY_STATIC);
            if (fi != null)
            {
                try { return Convert.ToInt32(fi.GetValue(null)); } catch { }
            }
            var pi = t.GetProperty(name, ANY_STATIC);
            if (pi != null)
            {
                try { return Convert.ToInt32(pi.GetValue(null, null)); } catch { }
            }
            return fallback;
        }

        private static float[] ReadFloatArrayConst(Type t, string name)
        {
            object raw = null;
            var fi = t.GetField(name, ANY_STATIC);
            if (fi != null) { try { raw = fi.GetValue(null); } catch { } }
            if (raw == null)
            {
                var pi = t.GetProperty(name, ANY_STATIC);
                if (pi != null) { try { raw = pi.GetValue(null, null); } catch { } }
            }

            if (raw is IEnumerable seq)
            {
                var list = new List<float>();
                foreach (var item in seq)
                    list.Add(Convert.ToSingle(item));
                if (list.Count > 0) return list.ToArray();
            }

            return new float[] { 0.16f, 0.44f, 0.70f, 0.86f };
        }
    }
}