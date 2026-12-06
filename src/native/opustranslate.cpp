#include <windows.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <string>
#include <vector>
#include <algorithm>
#include <cmath>
#include "onnxruntime_c_api.h"

struct OpusModel {
    const OrtApi* api;
    OrtEnv* env;
    OrtSessionOptions* opts;
    OrtSession* encoder;
    OrtSession* decoder;
    OrtMemoryInfo* memInfo;
    OrtRunOptions* shrinkRunOpts;
};

#ifndef LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR
#define LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR 0x00000100
#endif
#ifndef LOAD_LIBRARY_SEARCH_SYSTEM32
#define LOAD_LIBRARY_SEARCH_SYSTEM32 0x00000800
#endif

static SRWLOCK g_ortLock = SRWLOCK_INIT;
static HMODULE g_ortModule = NULL;
static const OrtApi* g_ortApi = NULL;
// One logging environment per process. OrtEnv is a process-wide singleton in ONNX
// Runtime; the app now drops its sessions when idle and rebuilds them later, and
// recreating the environment on every cycle is exactly what the runtime warns about.
static OrtEnv* g_env = NULL;
static bool g_envArenaRegistered = false;
// Version of the runtime that is actually loaded, not the one this file was compiled
// against. Every optional session option is gated on it, so shipping a different
// onnxruntime.dll next to the app cannot turn a small optimisation into a hard failure.
static int g_ortMajor = 0;
static int g_ortMinor = 0;

struct ScopedSrwExclusive {
    SRWLOCK* lock;
    explicit ScopedSrwExclusive(SRWLOCK* l) : lock(l) { AcquireSRWLockExclusive(lock); }
    ~ScopedSrwExclusive() { ReleaseSRWLockExclusive(lock); }
};

struct ScopedOrtValue {
    const OrtApi* api;
    OrtValue* val;
    ScopedOrtValue(const OrtApi* a, OrtValue* v = NULL) : api(a), val(v) {}
    ~ScopedOrtValue() { reset(); }
    void reset(OrtValue* v = NULL) {
        if (val && api) api->ReleaseValue(val);
        val = v;
    }
    OrtValue** out() { return &val; }
};

struct ScopedShapeInfo {
    const OrtApi* api;
    OrtTensorTypeAndShapeInfo* info;
    explicit ScopedShapeInfo(const OrtApi* a) : api(a), info(NULL) {}
    ~ScopedShapeInfo() {
        if (info && api) api->ReleaseTensorTypeAndShapeInfo(info);
    }
};

struct ScopedSessionOptions {
    const OrtApi* api;
    OrtSessionOptions* opts;
    explicit ScopedSessionOptions(const OrtApi* a, OrtSessionOptions* o = NULL) : api(a), opts(o) {}
    ~ScopedSessionOptions() { reset(); }
    void reset(OrtSessionOptions* o = NULL) {
        if (opts && api) api->ReleaseSessionOptions(opts);
        opts = o;
    }
    OrtSessionOptions* release() {
        OrtSessionOptions* o = opts;
        opts = NULL;
        return o;
    }
};

struct ScopedSession {
    const OrtApi* api;
    OrtSession* session;
    explicit ScopedSession(const OrtApi* a, OrtSession* s = NULL) : api(a), session(s) {}
    ~ScopedSession() { reset(); }
    void reset(OrtSession* s = NULL) {
        if (session && api) api->ReleaseSession(session);
        session = s;
    }
    OrtSession* release() {
        OrtSession* s = session;
        session = NULL;
        return s;
    }
};

static HMODULE LoadPinnedOrtFromDir(const std::wstring& dir) {
    if (dir.empty()) return NULL;
    const wchar_t* rels[3] = { L"onnxruntime.dll", L"..\\onnxruntime.dll", L"..\\..\\onnxruntime.dll" };
    for (int i = 0; i < 3; ++i) {
        std::wstring candidate = dir + rels[i];
        HMODULE mod = LoadLibraryExW(candidate.c_str(), NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!mod && GetLastError() == ERROR_INVALID_PARAMETER) {
            mod = LoadLibraryExW(candidate.c_str(), NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
        }
        if (mod) return mod;
    }
    return NULL;
}

static std::wstring DirectoryOfPath(const wchar_t* path) {
    if (!path || !*path) return std::wstring();
    std::wstring p(path);
    size_t slash = p.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return std::wstring();
    return p.substr(0, slash + 1);
}

static void FreeStatus(const OrtApi* api, OrtStatus* st) {
    if (st && api) api->ReleaseStatus(st);
}

static void ReadVersion(const OrtApiBase* base) {
    g_ortMajor = g_ortMinor = 0;
    const char* text = base ? base->GetVersionString() : NULL;
    if (!text) return;
    int values[2] = { 0, 0 };
    int index = 0;
    for (const char* c = text; *c && index < 2; ++c) {
        if (*c >= '0' && *c <= '9') values[index] = values[index] * 10 + (*c - '0');
        else if (*c == '.' && index == 0) index = 1;
        else break;
    }
    g_ortMajor = values[0];
    g_ortMinor = values[1];
}

static const OrtApi* GetOrtLocked(const wchar_t* referencePath) {
    if (g_ortApi) return g_ortApi;
    if (!g_ortModule) {
        g_ortModule = GetModuleHandleW(L"onnxruntime.dll");
        if (!g_ortModule && referencePath) {
            g_ortModule = LoadPinnedOrtFromDir(DirectoryOfPath(referencePath));
        }
        if (!g_ortModule) {
            HMODULE selfMod = NULL;
            if (GetModuleHandleExW(
                    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                    reinterpret_cast<LPCWSTR>(&GetOrtLocked), &selfMod) && selfMod) {
                wchar_t selfPath[MAX_PATH * 4];
                DWORD len = GetModuleFileNameW(selfMod, selfPath, (DWORD)(sizeof(selfPath) / sizeof(selfPath[0])));
                if (len > 0 && len < (DWORD)(sizeof(selfPath) / sizeof(selfPath[0]))) {
                    g_ortModule = LoadPinnedOrtFromDir(DirectoryOfPath(selfPath));
                }
            }
        }
    }
    if (!g_ortModule) return NULL;
    typedef const OrtApiBase* (ORT_API_CALL *OrtGetApiBaseFn)(void);
    OrtGetApiBaseFn getBase = reinterpret_cast<OrtGetApiBaseFn>(
        reinterpret_cast<void*>(GetProcAddress(g_ortModule, "OrtGetApiBase")));
    if (!getBase) return NULL;
    const OrtApiBase* base = getBase();
    if (!base) return NULL;
    ReadVersion(base);
    for (uint32_t ver = 17; ver >= 10; --ver) {
        const OrtApi* api = base->GetApi(ver);
        if (api) {
            g_ortApi = api;
            return g_ortApi;
        }
    }
    return NULL;
}

static bool EnvFlag(const wchar_t* name, bool fallback) {
    wchar_t value[8];
    DWORD length = GetEnvironmentVariableW(name, value, 8);
    if (length == 0 || length >= 8) return fallback;
    return value[0] != L'0';
}

// A CPU arena keeps the peak allocation of the busiest run for the whole lifetime of
// the session: one decoded sentence pushed this process to ~450 MB of commit and never
// returned it. Turning it off makes allocations track the run instead. It trades some
// latency for that, so it stays an explicit switch: set ASK_EVERYWHERE_ORT_ARENA=0 to
// prefer the small footprint, leave it unset for the default runtime behaviour.
static bool ArenaDisabledByEnvironment() {
    wchar_t value[8];
    DWORD length = GetEnvironmentVariableW(L"ASK_EVERYWHERE_ORT_ARENA", value, 8);
    if (length == 0 || length >= 8) return false;
    return value[0] == L'0';
}

static bool GetOrtAndEnv(const wchar_t* referencePath, const OrtApi** outApi, OrtEnv** outEnv) {
    ScopedSrwExclusive guard(&g_ortLock);
    const OrtApi* api = GetOrtLocked(referencePath);
    if (!api) return false;
    if (!g_env) {
        OrtEnv* env = NULL;
        OrtStatus* envStatus = api->CreateEnv(ORT_LOGGING_LEVEL_ERROR, "AskEverywhereOpus", &env);
        if (envStatus) {
            api->ReleaseStatus(envStatus);
            return false;
        }
        g_env = env;
    }
    if (!g_envArenaRegistered && !ArenaDisabledByEnvironment()) {
        OrtMemoryInfo* envCpuInfo = NULL;
        OrtStatus* stInfo = api->CreateCpuMemoryInfo(OrtArenaAllocator, OrtMemTypeDefault, &envCpuInfo);
        if (!stInfo && envCpuInfo) {
            OrtArenaCfg* arenaCfg = NULL;
            const char* cfgKeys[4] = {
                "arena_extend_strategy",
                "initial_chunk_size_bytes",
                "max_power_of_two_extend_bytes",
                "max_dead_bytes_per_chunk"
            };
            size_t cfgVals[4] = {
                0,                          // kNextPowerOfTwo: reuse blocks across growing autoregressive decode steps
                (size_t)(1 * 1024 * 1024),  // 1 MB initial chunk
                (size_t)(32 * 1024 * 1024), // cap power-of-two jump at 32 MB
                (size_t)(16 * 1024 * 1024)  // split threshold
            };
            OrtStatus* stCfg = api->CreateArenaCfgV2(cfgKeys, cfgVals, 4, &arenaCfg);
            if (stCfg || !arenaCfg) {
                if (stCfg) api->ReleaseStatus(stCfg);
                if (arenaCfg) { api->ReleaseArenaCfg(arenaCfg); arenaCfg = NULL; }
                stCfg = api->CreateArenaCfg(0, 0, 1024 * 1024, 16 * 1024 * 1024, &arenaCfg);
                if (stCfg) { api->ReleaseStatus(stCfg); }
            }
            if (arenaCfg) {
                OrtStatus* stReg = api->CreateAndRegisterAllocator(g_env, envCpuInfo, arenaCfg);
                if (!stReg) {
                    g_envArenaRegistered = true;
                } else {
                    api->ReleaseStatus(stReg);
                }
                api->ReleaseArenaCfg(arenaCfg);
            }
            api->ReleaseMemoryInfo(envCpuInfo);
        } else {
            if (stInfo) api->ReleaseStatus(stInfo);
            if (envCpuInfo) api->ReleaseMemoryInfo(envCpuInfo);
        }
    }
    *outApi = api;
    *outEnv = g_env;
    return true;
}

// universalOnly builds options that any runtime from 1.10 on accepts. The caller falls
// back to it when a richer option set is rejected, so an older or differently built
// onnxruntime.dll degrades in behaviour instead of failing to load.
static OrtSessionOptions* CreateOptions(const OrtApi* api, int threads, bool universalOnly) {
    OrtSessionOptions* opts = NULL;
    OrtStatus* st = api->CreateSessionOptions(&opts);
    if (st) { api->ReleaseStatus(st); return NULL; }

    FreeStatus(api, api->SetIntraOpNumThreads(opts, threads));
    FreeStatus(api, api->SetInterOpNumThreads(opts, 1));
    FreeStatus(api, api->SetSessionGraphOptimizationLevel(opts, ORT_ENABLE_ALL));
    // Source and decoder sequence lengths vary across requests and decoder steps.
    // A retained plan per shape costs more than reusing the arena, so the pattern is
    // off by default; ASK_EVERYWHERE_ORT_MEMPATTERN=1 switches it back on.
    if (!EnvFlag(L"ASK_EVERYWHERE_ORT_MEMPATTERN", false)) FreeStatus(api, api->DisableMemPattern(opts));
    if (universalOnly) return opts;

    if (ArenaDisabledByEnvironment()) FreeStatus(api, api->DisableCpuMemArena(opts));
    else if (g_envArenaRegistered) {
        FreeStatus(api, api->AddSessionConfigEntry(opts, "session.use_env_allocators", "1"));
    }
    // Workers otherwise spin for a while after every inference. The decoder runs a few
    // hundred nodes per token, so spinning keeps those handoffs cheap; it costs power
    // in an app that idles between screenshots, so ASK_EVERYWHERE_ORT_SPINNING=0 turns
    // it back off.
    FreeStatus(api, api->AddSessionConfigEntry(opts, "session.intra_op.allow_spinning",
        EnvFlag(L"ASK_EVERYWHERE_ORT_SPINNING", true) ? "1" : "0"));
    // 1.17 added loading model bytes straight from the file mapping, which skips a
    // temporary copy of the initializers while the session is built.
    if (g_ortMajor > 1 || (g_ortMajor == 1 && g_ortMinor >= 17))
        FreeStatus(api, api->AddSessionConfigEntry(opts, "session.use_ort_model_bytes_directly", "1"));
    // Diagnostics: ASK_EVERYWHERE_ORT_PROFILE=1 writes an ONNX Runtime profile next to
    // the working directory, which is the only way to see where a decoder step spends
    // its time on a machine that cannot run the Python graph tooling.
    if (EnvFlag(L"ASK_EVERYWHERE_ORT_PROFILE", false)) FreeStatus(api, api->EnableProfiling(opts, L"opus"));
    return opts;
}

extern "C" __declspec(dllexport) void* OpusLoad(const wchar_t* encoderPath, const wchar_t* decoderPath, int threads) {
    try {
        if (!encoderPath || !*encoderPath || !decoderPath || !*decoderPath) return NULL;
        const OrtApi* api = NULL;
        OrtEnv* env = NULL;
        if (!GetOrtAndEnv(encoderPath, &api, &env)) return NULL;

        if (threads <= 0) threads = 4;

        ScopedSessionOptions opts(api);
        ScopedSession encoder(api);
        ScopedSession decoder(api);
        for (int attempt = 0; attempt < 2 && !decoder.session; ++attempt) {
            opts.reset(CreateOptions(api, threads, attempt != 0));
            if (!opts.opts) return NULL;

            OrtSession* encRaw = NULL;
            OrtStatus* st = api->CreateSession(env, encoderPath, opts.opts, &encRaw);
            if (st) {
                api->ReleaseStatus(st);
                if (encRaw) api->ReleaseSession(encRaw);
                opts.reset();
                continue;
            }
            encoder.reset(encRaw);

            OrtSession* decRaw = NULL;
            st = api->CreateSession(env, decoderPath, opts.opts, &decRaw);
            if (st) {
                api->ReleaseStatus(st);
                if (decRaw) api->ReleaseSession(decRaw);
                encoder.reset();
                opts.reset();
                continue;
            }
            decoder.reset(decRaw);
        }
        if (!encoder.session || !decoder.session) return NULL;

        OrtMemoryInfo* memInfo = NULL;
        OrtStatus* st = api->CreateCpuMemoryInfo(OrtArenaAllocator, OrtMemTypeDefault, &memInfo);
        if (st) {
            api->ReleaseStatus(st);
            if (memInfo) api->ReleaseMemoryInfo(memInfo);
            return NULL;
        }

        OrtRunOptions* shrinkOpts = NULL;
        if (!ArenaDisabledByEnvironment() && g_envArenaRegistered) {
            OrtStatus* roSt = api->CreateRunOptions(&shrinkOpts);
            if (!roSt && shrinkOpts) {
                roSt = api->AddRunConfigEntry(shrinkOpts, "memory.enable_memory_arena_shrinkage", "cpu:0");
                if (roSt) {
                    api->ReleaseStatus(roSt);
                    api->ReleaseRunOptions(shrinkOpts);
                    shrinkOpts = NULL;
                }
            } else {
                if (roSt) api->ReleaseStatus(roSt);
                if (shrinkOpts) { api->ReleaseRunOptions(shrinkOpts); shrinkOpts = NULL; }
            }
        }

        OpusModel* m = new OpusModel();
        m->api = api;
        m->env = env;
        m->opts = opts.release();
        m->encoder = encoder.release();
        m->decoder = decoder.release();
        m->memInfo = memInfo;
        m->shrinkRunOpts = shrinkOpts;
        return m;
    } catch (...) {
        return NULL;
    }
}

// Translates a batch of sequences in a single encoder + batched greedy decoder pass.
// inputIds: flattened [batchSize * stride], where each row b has length inputLengths[b]
// and is padded with padTokenId up to stride.
// outTokens: flattened [batchSize * maxLen], outLengths: [batchSize].
static bool IsCanceled(const volatile LONG* flag) {
    return flag && InterlockedCompareExchange(const_cast<volatile LONG*>(flag), 0, 0) != 0;
}

static void ShrinkSharedArena(OpusModel* m, int eosTokenId) {
    if (!m || !m->api || !m->encoder || !m->memInfo || !m->shrinkRunOpts) return;
    const OrtApi* api = m->api;
    int64_t tinyIds[1] = { (int64_t)eosTokenId };
    int64_t tinyMask[1] = { 1 };
    int64_t tinyShape[2] = { 1, 1 };
    ScopedOrtValue tinyIdsTensor(api);
    ScopedOrtValue tinyMaskTensor(api);
    OrtStatus* st = api->CreateTensorWithDataAsOrtValue(
        m->memInfo, tinyIds, sizeof(tinyIds), tinyShape, 2, ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64, tinyIdsTensor.out());
    if (st) { api->ReleaseStatus(st); return; }
    st = api->CreateTensorWithDataAsOrtValue(
        m->memInfo, tinyMask, sizeof(tinyMask), tinyShape, 2, ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64, tinyMaskTensor.out());
    if (st) { api->ReleaseStatus(st); return; }
    const char* encInNames[2] = { "input_ids", "attention_mask" };
    const OrtValue* encInVals[2] = { tinyIdsTensor.val, tinyMaskTensor.val };
    const char* encOutNames[1] = { "last_hidden_state" };
    ScopedOrtValue tinyOut(api);
    st = api->Run(m->encoder, m->shrinkRunOpts, encInNames, encInVals, 2, encOutNames, 1, tinyOut.out());
    if (st) api->ReleaseStatus(st);
}

static int TranslateBatchInternal(
    void* handle,
    const int64_t* inputIds,
    const int32_t* inputLengths,
    int batchSize,
    int stride,
    int padTokenId,
    int eosTokenId,
    int maxLen,
    int32_t* outTokens,
    int32_t* outLengths,
    const volatile LONG* canceled)
{
    if (!handle || !inputIds || !inputLengths || batchSize <= 0 || stride <= 0 || !outTokens || !outLengths || maxLen <= 0)
        return -1;
    if (IsCanceled(canceled)) return -10;
    try {
        OpusModel* m = (OpusModel*)handle;
        const OrtApi* api = m->api;
        if (!api || !m->encoder || !m->decoder || !m->memInfo) return -1;

        size_t totalInput = (size_t)batchSize * (size_t)stride;
        if (totalInput / (size_t)batchSize != (size_t)stride) return -1;
        size_t totalOutput = (size_t)batchSize * (size_t)maxLen;
        if (totalOutput / (size_t)batchSize != (size_t)maxLen) return -1;

        std::vector<int64_t> encInput(inputIds, inputIds + totalInput);
        std::vector<int64_t> encMask(totalInput, 0);
        int maxSrcLen = 0;
        for (int b = 0; b < batchSize; ++b) {
            outLengths[b] = 0;
            int rawLen = (int)inputLengths[b];
            if (rawLen < 0) return -1;
            int len = std::min(stride, rawLen);
            if (len > maxSrcLen) maxSrcLen = len;
            for (int i = 0; i < len; ++i) {
                encMask[(size_t)b * (size_t)stride + (size_t)i] = 1;
            }
        }

        int64_t encShape[2] = { (int64_t)batchSize, (int64_t)stride };
        ScopedOrtValue inputIdsTensor(api);
        ScopedOrtValue maskTensor(api);
        OrtStatus* st = api->CreateTensorWithDataAsOrtValue(
            m->memInfo, encInput.data(), encInput.size() * sizeof(int64_t),
            encShape, 2, ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64, inputIdsTensor.out());
        if (st) { api->ReleaseStatus(st); return -2; }

        st = api->CreateTensorWithDataAsOrtValue(
            m->memInfo, encMask.data(), encMask.size() * sizeof(int64_t),
            encShape, 2, ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64, maskTensor.out());
        if (st) { api->ReleaseStatus(st); return -3; }

        const char* encInNames[2] = { "input_ids", "attention_mask" };
        const OrtValue* encInVals[2] = { inputIdsTensor.val, maskTensor.val };
        const char* encOutNames[1] = { "last_hidden_state" };
        ScopedOrtValue hiddenStatesTensor(api);

        st = api->Run(m->encoder, NULL, encInNames, encInVals, 2, encOutNames, 1, hiddenStatesTensor.out());
        inputIdsTensor.reset();
        if (st || !hiddenStatesTensor.val) {
            if (st) api->ReleaseStatus(st);
            return -4;
        }

        float* encHiddenBase = NULL;
        int64_t hiddenDim = 0;
        {
            st = api->GetTensorMutableData(hiddenStatesTensor.val, (void**)&encHiddenBase);
            if (st || !encHiddenBase) { FreeStatus(api, st); return -4; }
            ScopedShapeInfo encInfo(api);
            st = api->GetTensorTypeAndShape(hiddenStatesTensor.val, &encInfo.info);
            if (st || !encInfo.info) { FreeStatus(api, st); return -4; }
            ONNXTensorElementDataType encElemType = ONNX_TENSOR_ELEMENT_DATA_TYPE_UNDEFINED;
            st = api->GetTensorElementType(encInfo.info, &encElemType);
            size_t encDimsCount = 0;
            OrtStatus* dimSt = api->GetDimensionsCount(encInfo.info, &encDimsCount);
            if (st || dimSt || encElemType != ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT || encDimsCount != 3) {
                FreeStatus(api, st); FreeStatus(api, dimSt); return -4;
            }
            int64_t encDims[3] = { 0, 0, 0 };
            st = api->GetDimensions(encInfo.info, encDims, 3);
            if (st || encDims[0] != batchSize || encDims[1] != stride || encDims[2] < 1 || encDims[2] > 16384) {
                FreeStatus(api, st); return -4;
            }
            hiddenDim = encDims[2];
        }

        std::vector<std::vector<int64_t> > decSeqs(batchSize);
        std::vector<int> activeRows(batchSize);
        for (int b = 0; b < batchSize; ++b) {
            decSeqs[b].reserve(maxLen + 1);
            decSeqs[b].push_back((int64_t)padTokenId);
            activeRows[b] = b;
        }

        const char* decInNames[3] = { "encoder_attention_mask", "input_ids", "encoder_hidden_states" };
        const char* decOutNames[1] = { "logits" };

        int limit = std::min(maxLen, std::max(24, maxSrcLen * 2 + 16));
        std::vector<int64_t> flatDecIds;
        flatDecIds.reserve((size_t)batchSize * (size_t)(limit + 1));

        std::vector<int64_t> activeMaskBuf;
        std::vector<float> activeHiddenBuf;
        ScopedOrtValue activeMaskTensor(api);
        ScopedOrtValue activeHiddenTensor(api);
        bool activeTensorsDirty = false;
        size_t rowHiddenElems = (size_t)stride * (size_t)hiddenDim;

        int result = 0;
        for (int step = 0; step < limit; ++step) {
            if (IsCanceled(canceled)) { result = -10; break; }
            int activeCount = (int)activeRows.size();
            if (activeCount == 0) break;

            if (activeCount < batchSize && activeTensorsDirty) {
                activeHiddenTensor.reset();
                activeMaskTensor.reset();
                activeMaskBuf.resize((size_t)activeCount * (size_t)stride);
                activeHiddenBuf.resize((size_t)activeCount * rowHiddenElems);
                for (int a = 0; a < activeCount; ++a) {
                    int orig = activeRows[a];
                    memcpy(&activeMaskBuf[(size_t)a * (size_t)stride],
                        &encMask[(size_t)orig * (size_t)stride], (size_t)stride * sizeof(int64_t));
                    memcpy(&activeHiddenBuf[(size_t)a * rowHiddenElems],
                        encHiddenBase + (size_t)orig * rowHiddenElems, rowHiddenElems * sizeof(float));
                }
                int64_t actMaskShape[2] = { (int64_t)activeCount, (int64_t)stride };
                int64_t actHidShape[3] = { (int64_t)activeCount, (int64_t)stride, hiddenDim };
                st = api->CreateTensorWithDataAsOrtValue(
                    m->memInfo, activeMaskBuf.data(), activeMaskBuf.size() * sizeof(int64_t),
                    actMaskShape, 2, ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64, activeMaskTensor.out());
                if (st) { api->ReleaseStatus(st); result = -5; break; }
                st = api->CreateTensorWithDataAsOrtValue(
                    m->memInfo, activeHiddenBuf.data(), activeHiddenBuf.size() * sizeof(float),
                    actHidShape, 3, ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, activeHiddenTensor.out());
                if (st) { api->ReleaseStatus(st); result = -5; break; }
                activeTensorsDirty = false;
            }

            int seqLen = step + 1;
            flatDecIds.resize((size_t)activeCount * (size_t)seqLen);
            for (int a = 0; a < activeCount; ++a) {
                int orig = activeRows[a];
                memcpy(&flatDecIds[(size_t)a * (size_t)seqLen], decSeqs[orig].data(), (size_t)seqLen * sizeof(int64_t));
            }

            int64_t decShape[2] = { (int64_t)activeCount, (int64_t)seqLen };
            ScopedOrtValue decIdsTensor(api);
            st = api->CreateTensorWithDataAsOrtValue(
                m->memInfo, flatDecIds.data(), flatDecIds.size() * sizeof(int64_t),
                decShape, 2, ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64, decIdsTensor.out());
            if (st) { api->ReleaseStatus(st); result = -5; break; }

            const OrtValue* useMask = activeCount == batchSize ? maskTensor.val : activeMaskTensor.val;
            const OrtValue* useHidden = activeCount == batchSize ? hiddenStatesTensor.val : activeHiddenTensor.val;
            const OrtValue* decInVals[3] = { useMask, decIdsTensor.val, useHidden };
            ScopedOrtValue logitsTensor(api);
            st = api->Run(m->decoder, NULL, decInNames, decInVals, 3, decOutNames, 1, logitsTensor.out());
            decIdsTensor.reset();
            if (st || !logitsTensor.val) {
                if (st) api->ReleaseStatus(st);
                result = -6; break;
            }

            if (IsCanceled(canceled)) { result = -10; break; }

            float* logitsData = NULL;
            st = api->GetTensorMutableData(logitsTensor.val, (void**)&logitsData);
            if (st || !logitsData) { FreeStatus(api, st); result = -7; break; }

            ScopedShapeInfo shapeInfo(api);
            st = api->GetTensorTypeAndShape(logitsTensor.val, &shapeInfo.info);
            if (st || !shapeInfo.info) { FreeStatus(api, st); result = -8; break; }

            ONNXTensorElementDataType elemType = ONNX_TENSOR_ELEMENT_DATA_TYPE_UNDEFINED;
            st = api->GetTensorElementType(shapeInfo.info, &elemType);
            if (st || elemType != ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT) { FreeStatus(api, st); result = -8; break; }

            size_t dimCount = 0;
            st = api->GetDimensionsCount(shapeInfo.info, &dimCount);
            if (st || dimCount != 3) { FreeStatus(api, st); result = -8; break; }

            int64_t dims[3] = { 0, 0, 0 };
            st = api->GetDimensions(shapeInfo.info, dims, 3);
            if (st || dims[0] != activeCount || dims[1] != seqLen || dims[2] < 1 || dims[2] > 2000000) {
                FreeStatus(api, st); result = -8; break;
            }
            int vocabSize = (int)dims[2];

            std::vector<int> nextActive;
            nextActive.reserve(activeCount);
            for (int a = 0; a < activeCount; ++a) {
                int orig = activeRows[a];
                const float* lastLogits = logitsData + (((size_t)a * (size_t)seqLen + (size_t)(seqLen - 1)) * (size_t)vocabSize);
                const std::vector<int64_t>& hist = decSeqs[orig];
                int prev1 = hist.size() >= 2 ? (int)hist[hist.size() - 1] : -1;
                int prev2 = hist.size() >= 3 ? (int)hist[hist.size() - 2] : -1;

                int bestId = eosTokenId;
                float bestVal = -1e30f;

                for (int v = 0; v < vocabSize; ++v) {
                    if (v == padTokenId) continue;
                    float val = lastLogits[v];
                    if (val <= bestVal) continue;
                    if (v == prev1 && v == prev2) val -= 8.0f;
                    if (val <= bestVal) continue;
                    if (hist.size() >= 4 && prev1 >= 0 && prev2 >= 0) {
                        for (size_t k = 1; k + 2 < hist.size(); ++k) {
                            if ((int)hist[k] == prev2 && (int)hist[k + 1] == prev1 && (int)hist[k + 2] == v) {
                                val -= 10.0f;
                                break;
                            }
                        }
                    }
                    if (val > bestVal) {
                        bestVal = val;
                        bestId = v;
                    }
                }

                if (bestId != eosTokenId) {
                    decSeqs[orig].push_back((int64_t)bestId);
                    int pos = outLengths[orig];
                    if (pos >= 0 && pos < maxLen) {
                        outTokens[(size_t)orig * (size_t)maxLen + (size_t)pos] = bestId;
                        outLengths[orig] = pos + 1;
                    }
                    nextActive.push_back(orig);
                }
            }

            if (nextActive.empty()) break;
            if (nextActive.size() < activeRows.size()) {
                activeRows.swap(nextActive);
                activeTensorsDirty = true;
            }
        }

        activeHiddenTensor.reset();
        activeMaskTensor.reset();
        hiddenStatesTensor.reset();
        maskTensor.reset();

        if (result == 0) {
            ShrinkSharedArena(m, eosTokenId);
        } else {
            for (int b = 0; b < batchSize; ++b) outLengths[b] = 0;
        }
        return result;
    } catch (...) {
        if (outLengths && batchSize > 0) {
            for (int b = 0; b < batchSize; ++b) outLengths[b] = 0;
        }
        return -99;
    }
}

extern "C" __declspec(dllexport) int OpusTranslateBatch(
    void* handle, const int64_t* inputIds, const int32_t* inputLengths, int batchSize,
    int stride, int padTokenId, int eosTokenId, int maxLen, int32_t* outTokens, int32_t* outLengths) {
    return TranslateBatchInternal(handle, inputIds, inputLengths, batchSize, stride,
        padTokenId, eosTokenId, maxLen, outTokens, outLengths, NULL);
}

extern "C" __declspec(dllexport) int OpusTranslateBatchCancelable(
    void* handle, const int64_t* inputIds, const int32_t* inputLengths, int batchSize,
    int stride, int padTokenId, int eosTokenId, int maxLen, int32_t* outTokens, int32_t* outLengths,
    const volatile LONG* canceled) {
    return TranslateBatchInternal(handle, inputIds, inputLengths, batchSize, stride,
        padTokenId, eosTokenId, maxLen, outTokens, outLengths, canceled);
}

extern "C" __declspec(dllexport) int OpusTranslate(
    void* handle,
    const int64_t* inputIds,
    int inputLen,
    int padTokenId,
    int eosTokenId,
    int maxLen,
    int32_t* outTokens)
{
    if (!outTokens || inputLen <= 0 || maxLen <= 0) return -1;
    int32_t inLen = inputLen;
    int32_t outLen = 0;
    int rc = OpusTranslateBatch(handle, inputIds, &inLen, 1, inputLen, padTokenId, eosTokenId, maxLen, outTokens, &outLen);
    return rc == 0 ? outLen : rc;
}

extern "C" __declspec(dllexport) void OpusFree(void* handle) {
    if (!handle) return;
    try {
        OpusModel* m = (OpusModel*)handle;
        const OrtApi* api = m->api;
        if (api) {
            if (m->shrinkRunOpts) api->ReleaseRunOptions(m->shrinkRunOpts);
            if (m->memInfo) api->ReleaseMemoryInfo(m->memInfo);
            if (m->decoder) api->ReleaseSession(m->decoder);
            if (m->encoder) api->ReleaseSession(m->encoder);
            if (m->opts) api->ReleaseSessionOptions(m->opts);
        }
        // The environment is intentionally kept: OrtEnv is a process-wide singleton and
        // the app reloads this engine whenever a translation follows an idle period.
        m->env = NULL;
        delete m;
    } catch (...) {
    }
}
