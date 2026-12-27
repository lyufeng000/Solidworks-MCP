#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wchar.h>
#include <stdlib.h>
#include <stdio.h>

#define MAX_PATH_BUF 4096

typedef struct {
    wchar_t app_dir[MAX_PATH_BUF];
    wchar_t server_dir[MAX_PATH_BUF];
    wchar_t target_exe[MAX_PATH_BUF];
    wchar_t target_dll[MAX_PATH_BUF];
    wchar_t dotnet_root[MAX_PATH_BUF];
    wchar_t sw_install_dir[MAX_PATH_BUF];
    int use_private_runtime;
    int has_config;
} LauncherConfig;

static int file_exists_w(const wchar_t* path) {
    if (!path || !path[0]) return 0;
    DWORD attr = GetFileAttributesW(path);
    return (attr != INVALID_FILE_ATTRIBUTES) && ((attr & FILE_ATTRIBUTE_DIRECTORY) == 0);
}

static int dir_exists_w(const wchar_t* path) {
    if (!path || !path[0]) return 0;
    DWORD attr = GetFileAttributesW(path);
    return (attr != INVALID_FILE_ATTRIBUTES) && ((attr & FILE_ATTRIBUTE_DIRECTORY) != 0);
}

static void trim_inplace(wchar_t* s) {
    if (!s) return;
    wchar_t* start = s;
    while (*start == L' ' || *start == L'\t' || *start == L'\r' || *start == L'\n') start++;
    if (start != s) memmove(s, start, (wcslen(start) + 1) * sizeof(wchar_t));
    size_t len = wcslen(s);
    while (len > 0 && (s[len - 1] == L' ' || s[len - 1] == L'\t' || s[len - 1] == L'\r' || s[len - 1] == L'\n')) {
        s[--len] = L'\0';
    }
}

static void strip_quotes(wchar_t* s) {
    size_t len = wcslen(s);
    if (len >= 2 && s[0] == L'"' && s[len - 1] == L'"') {
        memmove(s, s + 1, (len - 1) * sizeof(wchar_t));
        s[len - 2] = L'\0';
    }
}

static void dirname_w(const wchar_t* path, wchar_t* out, size_t out_cap) {
    wcsncpy(out, path, out_cap - 1);
    out[out_cap - 1] = L'\0';
    size_t len = wcslen(out);
    while (len > 0 && (out[len - 1] == L'\\' || out[len - 1] == L'/')) {
        out[--len] = L'\0';
    }
    wchar_t* slash = wcsrchr(out, L'\\');
    wchar_t* fslash = wcsrchr(out, L'/');
    if (fslash && (!slash || fslash > slash)) slash = fslash;
    if (slash) {
        if (slash == out + 2 && out[1] == L':') {
            slash[1] = L'\0';
        } else {
            *slash = L'\0';
        }
    } else {
        out[0] = L'\0';
    }
}

static void join_path_w(const wchar_t* base, const wchar_t* rel, wchar_t* out, size_t out_cap) {
    if (!base || !base[0]) {
        wcsncpy(out, rel, out_cap - 1);
        out[out_cap - 1] = L'\0';
        return;
    }
    size_t blen = wcslen(base);
    int need_sep = (blen > 0 && base[blen - 1] != L'\\' && base[blen - 1] != L'/');
    _snwprintf(out, out_cap, need_sep ? L"%ls\\%ls" : L"%ls%ls", base, rel);
    out[out_cap - 1] = L'\0';
}

static void resolve_rel_path(const wchar_t* base_dir, const wchar_t* val, wchar_t* out, size_t out_cap) {
    if (!val || !val[0]) {
        out[0] = L'\0';
        return;
    }
    int is_abs = (wcslen(val) >= 2 && val[1] == L':') ||
                 (val[0] == L'\\' && val[1] == L'\\');
    wchar_t combined[MAX_PATH_BUF];
    if (is_abs) {
        wcsncpy(combined, val, MAX_PATH_BUF - 1);
        combined[MAX_PATH_BUF - 1] = L'\0';
    } else {
        join_path_w(base_dir, val, combined, MAX_PATH_BUF);
    }
    DWORD n = GetFullPathNameW(combined, (DWORD)out_cap, out, NULL);
    if (n == 0 || n >= out_cap) {
        wcsncpy(out, combined, out_cap - 1);
        out[out_cap - 1] = L'\0';
    }
}

static int load_config_file(const wchar_t* cfg_path, const wchar_t* cfg_dir, LauncherConfig* cfg) {
    HANDLE h = CreateFileW(cfg_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                           NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return 0;

    LARGE_INTEGER sz;
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart > 1024 * 1024) {
        CloseHandle(h);
        return 0;
    }

    DWORD bytes_to_read = (DWORD)sz.QuadPart;
    char* raw = (char*)malloc(bytes_to_read + 1);
    if (!raw) {
        CloseHandle(h);
        return 0;
    }

    DWORD bytes_read = 0;
    BOOL ok = ReadFile(h, raw, bytes_to_read, &bytes_read, NULL);
    CloseHandle(h);
    if (!ok) {
        free(raw);
        return 0;
    }
    raw[bytes_read] = '\0';

    const char* text = raw;
    DWORD text_len = bytes_read;
    if (text_len >= 3 && (unsigned char)text[0] == 0xEF &&
        (unsigned char)text[1] == 0xBB && (unsigned char)text[2] == 0xBF) {
        text += 3;
        text_len -= 3;
    }

    int wlen = MultiByteToWideChar(CP_UTF8, 0, text, (int)text_len, NULL, 0);
    if (wlen <= 0) {
        free(raw);
        return 0;
    }
    wchar_t* wbuf = (wchar_t*)malloc((wlen + 1) * sizeof(wchar_t));
    if (!wbuf) {
        free(raw);
        return 0;
    }
    MultiByteToWideChar(CP_UTF8, 0, text, (int)text_len, wbuf, wlen);
    wbuf[wlen] = L'\0';
    free(raw);

    wchar_t* p = wbuf;
    while (*p) {
        wchar_t* nl = wcschr(p, L'\n');
        if (nl) *nl = L'\0';
        trim_inplace(p);
        if (p[0] && p[0] != L'#' && p[0] != L';') {
            wchar_t* eq = wcschr(p, L'=');
            if (eq) {
                *eq = L'\0';
                wchar_t* key = p;
                wchar_t* val = eq + 1;
                trim_inplace(key);
                trim_inplace(val);
                strip_quotes(val);
                if (_wcsicmp(key, L"APP_DIR") == 0) {
                    resolve_rel_path(cfg_dir, val, cfg->app_dir, MAX_PATH_BUF);
                } else if (_wcsicmp(key, L"SERVER_DIR") == 0) {
                    resolve_rel_path(cfg_dir, val, cfg->server_dir, MAX_PATH_BUF);
                } else if (_wcsicmp(key, L"TARGET_EXE") == 0) {
                    resolve_rel_path(cfg_dir, val, cfg->target_exe, MAX_PATH_BUF);
                } else if (_wcsicmp(key, L"TARGET_DLL") == 0) {
                    resolve_rel_path(cfg_dir, val, cfg->target_dll, MAX_PATH_BUF);
                } else if (_wcsicmp(key, L"DOTNET_ROOT") == 0) {
                    resolve_rel_path(cfg_dir, val, cfg->dotnet_root, MAX_PATH_BUF);
                } else if (_wcsicmp(key, L"SW_INSTALL_DIR") == 0) {
                    resolve_rel_path(cfg_dir, val, cfg->sw_install_dir, MAX_PATH_BUF);
                } else if (_wcsicmp(key, L"USE_PRIVATE_RUNTIME") == 0) {
                    cfg->use_private_runtime = (_wcsicmp(val, L"1") == 0 || _wcsicmp(val, L"true") == 0);
                }
            }
        }
        if (!nl) break;
        p = nl + 1;
    }

    free(wbuf);
    cfg->has_config = 1;
    return 1;
}

static void set_env_if_missing(const wchar_t* name, const wchar_t* value) {
    if (!value || !value[0]) return;
    DWORD len = GetEnvironmentVariableW(name, NULL, 0);
    if (len == 0 && GetLastError() == ERROR_ENVVAR_NOT_FOUND) {
        SetEnvironmentVariableW(name, value);
    }
}

static const wchar_t* skip_argv0(const wchar_t* cmd) {
    if (!cmd) return L"";
    const wchar_t* p = cmd;
    while (*p == L' ' || *p == L'\t') p++;
    if (*p == L'"') {
        p++;
        while (*p && *p != L'"') p++;
        if (*p == L'"') p++;
    } else {
        while (*p && *p != L' ' && *p != L'\t') p++;
    }
    while (*p == L' ' || *p == L'\t') p++;
    return p;
}

static void write_stderr_utf8(const char* msg) {
    HANDLE h = GetStdHandle(STD_ERROR_HANDLE);
    if (h != INVALID_HANDLE_VALUE && h != NULL) {
        DWORD written = 0;
        WriteFile(h, msg, (DWORD)strlen(msg), &written, NULL);
    }
}

int wmain(void) {
    wchar_t exe_path[MAX_PATH_BUF];
    DWORD n = GetModuleFileNameW(NULL, exe_path, MAX_PATH_BUF);
    if (n == 0 || n >= MAX_PATH_BUF) {
        write_stderr_utf8("sw: failed to resolve launcher path.\n");
        return 3;
    }

    wchar_t exe_dir[MAX_PATH_BUF];
    dirname_w(exe_path, exe_dir, MAX_PATH_BUF);

    LauncherConfig cfg;
    ZeroMemory(&cfg, sizeof(cfg));

    wchar_t cfg_path[MAX_PATH_BUF];
    join_path_w(exe_dir, L"sw.cfg", cfg_path, MAX_PATH_BUF);
    load_config_file(cfg_path, exe_dir, &cfg);

    if (!cfg.app_dir[0]) {
        wchar_t parent_dir[MAX_PATH_BUF];
        dirname_w(exe_dir, parent_dir, MAX_PATH_BUF);
        wchar_t probe_server[MAX_PATH_BUF];
        join_path_w(parent_dir, L"server\\SolidworksMcp.dll", probe_server, MAX_PATH_BUF);
        wchar_t probe_sibling[MAX_PATH_BUF];
        join_path_w(exe_dir, L"SolidworksMcp.dll", probe_sibling, MAX_PATH_BUF);
        if (file_exists_w(probe_server)) {
            wcsncpy(cfg.app_dir, parent_dir, MAX_PATH_BUF - 1);
        } else if (file_exists_w(probe_sibling)) {
            wcsncpy(cfg.app_dir, exe_dir, MAX_PATH_BUF - 1);
        } else {
            wchar_t probe_local[MAX_PATH_BUF];
            join_path_w(parent_dir, L"apps\\solidworks", probe_local, MAX_PATH_BUF);
            if (dir_exists_w(probe_local)) {
                wcsncpy(cfg.app_dir, probe_local, MAX_PATH_BUF - 1);
            } else {
                wcsncpy(cfg.app_dir, parent_dir, MAX_PATH_BUF - 1);
            }
        }
    }

    if (!cfg.server_dir[0]) {
        wchar_t candidate[MAX_PATH_BUF];
        join_path_w(cfg.app_dir, L"server", candidate, MAX_PATH_BUF);
        if (dir_exists_w(candidate)) {
            wcsncpy(cfg.server_dir, candidate, MAX_PATH_BUF - 1);
        } else {
            wcsncpy(cfg.server_dir, cfg.app_dir, MAX_PATH_BUF - 1);
        }
    }

    if (!cfg.target_dll[0]) {
        join_path_w(cfg.server_dir, L"SolidworksMcp.dll", cfg.target_dll, MAX_PATH_BUF);
    }
    if (!cfg.target_exe[0]) {
        join_path_w(cfg.server_dir, L"SolidworksMcp.exe", cfg.target_exe, MAX_PATH_BUF);
    }

    if (!cfg.dotnet_root[0]) {
        wchar_t bundled_runtime[MAX_PATH_BUF];
        join_path_w(cfg.app_dir, L"runtime", bundled_runtime, MAX_PATH_BUF);
        wchar_t bundled_dotnet[MAX_PATH_BUF];
        join_path_w(bundled_runtime, L"dotnet.exe", bundled_dotnet, MAX_PATH_BUF);
        if (file_exists_w(bundled_dotnet)) {
            wcsncpy(cfg.dotnet_root, bundled_runtime, MAX_PATH_BUF - 1);
            cfg.use_private_runtime = 1;
        }
    }

    if (cfg.app_dir[0]) {
        SetEnvironmentVariableW(L"SW_CLI_APP_DIR", cfg.app_dir);
    }
    if (cfg.sw_install_dir[0]) {
        set_env_if_missing(L"SW_INSTALL_DIR", cfg.sw_install_dir);
    }

    wchar_t dotnet_exe[MAX_PATH_BUF];
    dotnet_exe[0] = L'\0';
    if (cfg.dotnet_root[0]) {
        join_path_w(cfg.dotnet_root, L"dotnet.exe", dotnet_exe, MAX_PATH_BUF);
    }

    wchar_t app_path[MAX_PATH_BUF];
    wchar_t prefix[MAX_PATH_BUF * 2 + 16];
    int use_dotnet = 0;

    if (cfg.use_private_runtime && file_exists_w(dotnet_exe)) {
        SetEnvironmentVariableW(L"DOTNET_ROOT", cfg.dotnet_root);
        SetEnvironmentVariableW(L"DOTNET_ROOT_X64", cfg.dotnet_root);
        SetEnvironmentVariableW(L"DOTNET_MULTILEVEL_LOOKUP", L"0");
        SetEnvironmentVariableW(L"DOTNET_ROLL_FORWARD", L"LatestPatch");
        wcsncpy(app_path, dotnet_exe, MAX_PATH_BUF - 1);
        app_path[MAX_PATH_BUF - 1] = L'\0';
        use_dotnet = 1;
    } else if (file_exists_w(cfg.target_exe)) {
        if (cfg.dotnet_root[0]) {
            set_env_if_missing(L"DOTNET_ROOT", cfg.dotnet_root);
            set_env_if_missing(L"DOTNET_ROOT_X64", cfg.dotnet_root);
        }
        wcsncpy(app_path, cfg.target_exe, MAX_PATH_BUF - 1);
        app_path[MAX_PATH_BUF - 1] = L'\0';
        use_dotnet = 0;
    } else if (file_exists_w(dotnet_exe)) {
        set_env_if_missing(L"DOTNET_ROOT", cfg.dotnet_root);
        set_env_if_missing(L"DOTNET_ROOT_X64", cfg.dotnet_root);
        wcsncpy(app_path, dotnet_exe, MAX_PATH_BUF - 1);
        app_path[MAX_PATH_BUF - 1] = L'\0';
        use_dotnet = 1;
    } else {
        DWORD found = SearchPathW(NULL, L"dotnet.exe", NULL, MAX_PATH_BUF, app_path, NULL);
        if (found == 0 || found >= MAX_PATH_BUF) {
            write_stderr_utf8("sw: missing .NET 10 Desktop Runtime (dotnet.exe not found). Reinstall using standalone bundle or install .NET 10 Desktop Runtime x64.\n");
            return 3;
        }
        use_dotnet = 1;
    }

    if (use_dotnet) {
        if (!file_exists_w(cfg.target_dll)) {
            write_stderr_utf8("sw: SolidworksMcp.dll not found. Check sw.cfg or reinstall.\n");
            return 3;
        }
        _snwprintf(prefix, MAX_PATH_BUF * 2 + 16, L"\"%ls\" \"%ls\"", app_path, cfg.target_dll);
    } else {
        _snwprintf(prefix, MAX_PATH_BUF * 2 + 16, L"\"%ls\"", app_path);
    }
    prefix[MAX_PATH_BUF * 2 + 15] = L'\0';

    const wchar_t* tail = skip_argv0(GetCommandLineW());
    size_t prefix_len = wcslen(prefix);
    size_t tail_len = wcslen(tail);
    size_t total_len = prefix_len + (tail_len > 0 ? 1 + tail_len : 0) + 1;

    wchar_t* cmd_line = (wchar_t*)malloc(total_len * sizeof(wchar_t));
    if (!cmd_line) return 3;
    wcscpy(cmd_line, prefix);
    if (tail_len > 0) {
        wcscat(cmd_line, L" ");
        wcscat(cmd_line, tail);
    }

    SetConsoleCtrlHandler(NULL, TRUE);

    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    ZeroMemory(&pi, sizeof(pi));
    si.cb = sizeof(si);

    BOOL ok = CreateProcessW(
        app_path,
        cmd_line,
        NULL,
        NULL,
        TRUE,
        0,
        NULL,
        NULL,
        &si,
        &pi
    );

    free(cmd_line);
    if (!ok) {
        write_stderr_utf8("sw: failed to launch SolidworksMcp runtime process.\n");
        return 3;
    }

    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD exit_code = 1;
    GetExitCodeProcess(pi.hProcess, &exit_code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)exit_code;
}
