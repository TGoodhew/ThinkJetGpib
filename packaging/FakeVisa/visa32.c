/* A stand-in for NI-VISA in the sandbox test: a slow printer that "prints" to C:\Results\printed.bin.
   C:\Results\fake-ms.txt is how long each write takes; while C:\Results\paper-out.txt exists, writes
   time out. A Device Clear is recorded as <CLEAR>. Built by Invoke-SandboxTest.ps1, never shipped. */
#include <windows.h>
#include <stdio.h>
#define API __stdcall
typedef unsigned long U;

static void Append(const void *data, U n) {
    FILE *f = fopen("C:\\Results\\printed.bin", "ab");
    if (f) { fwrite(data, 1, n, f); fclose(f); }
}

long API viOpenDefaultRM(U *rm) { *rm = 1; return 0; }
long API viOpen(U rm, const char *name, U mode, U timeout, U *session) { *session = 2; return 0; }
long API viClose(U session) { return 0; }
long API viSetAttribute(U session, U attribute, UINT_PTR value) { return 0; }
long API viClear(U session) { Append("<CLEAR>", 7); return 0; }
long API viStatusDesc(U session, long status, char *text) { strcpy(text, "Stand-in printer: timeout"); return 0; }
long API viWrite(U session, const unsigned char *data, U n, U *written) {
    int ms = 0;
    FILE *f;
    *written = 0;
    if (GetFileAttributesA("C:\\Results\\paper-out.txt") != INVALID_FILE_ATTRIBUTES) return (long)0xBFFF0015;
    f = fopen("C:\\Results\\fake-ms.txt", "r");
    if (f) { fscanf(f, "%d", &ms); fclose(f); }
    Sleep(ms);
    Append(data, n);
    *written = n;
    return 0;
}
