//========= Copyright 2018, HTC Corporation. All rights reserved. ===========
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ViveSR
{
    namespace anipal
    {
        namespace Eye
        {
            public class SRanipal_Eye_Framework : MonoBehaviour
            {
                public enum FrameworkStatus { STOP, START, WORKING, ERROR, NOT_SUPPORT }
                /// <summary>
                /// The status of the anipal engine.
                /// </summary>
                public static FrameworkStatus Status { get; protected set; }

                /// <summary>
                /// Currently supported lip motion prediction engine's version.
                /// </summary>
                public enum SupportedEyeVersion { version1, version2 }

                /// <summary>
                /// Whether to enable anipal's Eye module.
                /// </summary>
                public bool EnableEye = true;

                /// <summary>
                /// Whether to use callback to get data.
                /// </summary>
                public bool EnableEyeDataCallback = false;

                /// <summary>
                /// Which version of eye prediction engine will be used, default is version 1.
                /// </summary>
                public SupportedEyeVersion EnableEyeVersion = SupportedEyeVersion.version1;
                private static SRanipal_Eye_Framework Mgr = null;
                public static SRanipal_Eye_Framework Instance
                {
                    get
                    {
                        if (Mgr == null)
                        {
                            Mgr = FindObjectOfType<SRanipal_Eye_Framework>();
                        }
                        if (Mgr == null)
                        {
                            Debug.LogError("SRanipal_Eye_Framework not found");
                        }
                        return Mgr;
                    }
                }

                void Start()
                {
                    StartFramework();
                }

                void OnDestroy()
                {
                    StopFramework();
                }

                public float InitWarnAfterSec = 10f;
                static System.Threading.Thread initThread;
                static volatile bool stopRequested;
                static volatile int initResult = int.MinValue;
                float initStartTime;
                bool initWarned;

                public static bool InitInProgress => initThread != null && initThread.IsAlive;

                public void StartFramework()
                {
                    if (!EnableEye) return;
                    if (Status == FrameworkStatus.WORKING || Status == FrameworkStatus.NOT_SUPPORT) return;
                    if (InitInProgress)
                    {
                        stopRequested = false;
                        Status = FrameworkStatus.START;
                        initStartTime = Time.realtimeSinceStartup;
                        initWarned = false;
                        return;
                    }

                    int type = EnableEyeVersion == SupportedEyeVersion.version1 ? SRanipal_Eye.ANIPAL_TYPE_EYE : SRanipal_Eye_v2.ANIPAL_TYPE_EYE_V2;
                    Status = FrameworkStatus.START;
                    stopRequested = false;
                    initResult = int.MinValue;
                    initStartTime = Time.realtimeSinceStartup;
                    initWarned = false;
                    Debug.Log("[SRanipal] Göz takibi başlatılıyor (arka planda)...");
                    initThread = new System.Threading.Thread(() =>
                    {
                        Error r;
                        try { r = SRanipal_API.Initial(type, IntPtr.Zero); }
                        catch (Exception) { r = Error.FAILED; }
                        if (stopRequested)
                        {
                            if (r == Error.WORK) { try { SRanipal_API.Release(type); } catch { } }
                            return;
                        }
                        initResult = (int)r;
                    }) { IsBackground = true, Name = "SRanipal Initial" };
                    initThread.Start();
                }

                void Update()
                {
                    if (Status != FrameworkStatus.START) return;
                    int r = initResult;
                    if (r == int.MinValue)
                    {
                        if (!initWarned && Time.realtimeSinceStartup - initStartTime > InitWarnAfterSec)
                        {
                            initWarned = true;
                            Debug.LogWarning($"[SRanipal] {InitWarnAfterSec:F0} sn'dir göz takibi başlamadı. SR_Runtime açık mı (görev çubuğunda robot simgesi, " +
                                             "yönetici olarak çalıştır)? SRanipal kurulu mu? Bu arada sahne göz takibi olmadan çalışır.");
                        }
                        return;
                    }
                    initResult = int.MinValue;
                    var result = (Error)r;
                    string v = EnableEyeVersion == SupportedEyeVersion.version1 ? "Eye" : "Eye v2";
                    if (result == Error.WORK)
                    {
                        Status = FrameworkStatus.WORKING;
                        Debug.Log($"[SRanipal] Initial {v} success! ({Time.realtimeSinceStartup - initStartTime:F1} sn)");
                    }
                    else if (result == Error.NOT_SUPPORT_EYE_TRACKING)
                    {
                        Status = FrameworkStatus.NOT_SUPPORT;
                        EnableEyeDataCallback = false;
                        Debug.Log("[SRanipal] Current HMD do not support eye tracking!");
                    }
                    else
                    {
                        Status = FrameworkStatus.ERROR;
                        Debug.LogError($"[SRanipal] Initial {v}: " + result);
                    }
                }

                public void StopFramework()
                {
                    if (InitInProgress)
                    {
                        stopRequested = true;
                        Debug.LogWarning("[SRanipal] Initial hâlâ sürüyor; Release atlandı (arka planda kapanacak).");
                        Status = FrameworkStatus.STOP;
                        return;
                    }
                    if (Status != FrameworkStatus.NOT_SUPPORT)
                    {
                        if (Status != FrameworkStatus.STOP)
                        {
                            if (EnableEyeVersion == SupportedEyeVersion.version1)
                            {
                                Error result = SRanipal_API.Release(SRanipal_Eye.ANIPAL_TYPE_EYE);
                                if (result == Error.WORK) Debug.Log("[SRanipal] Release Eye : " + result);
                                else Debug.LogError("[SRanipal] Release Eye : " + result);
                            }
                            else
                            {
                                Error result = SRanipal_API.Release(SRanipal_Eye_v2.ANIPAL_TYPE_EYE_V2);
                                if (result == Error.WORK) Debug.Log("[SRanipal] Release Eye v2: " + result);
                                else Debug.LogError("[SRanipal] Release Eye v2: " + result);
                            }
                        }
                        else
                        {
                            Debug.Log("[SRanipal] Stop Framework : module not on");
                        }
                    }
                    Status = FrameworkStatus.STOP;
                }
            }
        }
    }
}