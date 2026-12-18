#pragma once

#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
#include <ntstatus.h>
#include <wdf.h>
#include <string.h>

#include "vsp_serial.h"
#include "vsp_public.h"

#ifndef MAXULONG
#define MAXULONG 0xFFFFFFFFUL
#endif

#define VSP_RING_SIZE       (256u * 1024u)
#define VSP_PRIO_SIZE       64
#define VSP_MAX_PORTNAME    32

#define VSP_TRACE(msg) OutputDebugStringA("vsport: " msg "\n")

typedef struct _VSP_RING {
    PUCHAR Buffer;
    ULONG  Size;
    ULONG  Head;
    ULONG  Count;
} VSP_RING;

typedef enum _VSP_READ_MODE {
    VspReadNormal = 0,
    VspReadImmediate,   /* RI=MAXULONG, RTM=0, RTC=0: return what is there */
    VspReadAny          /* RI=MAXULONG, RTM=MAXULONG, 0<RTC<MAXULONG: wait for 1+ byte */
} VSP_READ_MODE;

typedef struct _FILE_CONTEXT {
    BOOLEAN IsControl;
    BOOLEAN Accepted;
} FILE_CONTEXT, *PFILE_CONTEXT;
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(FILE_CONTEXT, GetFileContext);

typedef struct _REQUEST_CONTEXT {
    ULONG Done;         /* bytes transferred so far for a request in progress */
} REQUEST_CONTEXT, *PREQUEST_CONTEXT;
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(REQUEST_CONTEXT, GetRequestContext);

typedef struct _DEVICE_CONTEXT {
    WDFDEVICE           Device;
    CRITICAL_SECTION    Lock;
    BOOLEAN             LockInitialized;

    WCHAR               PortName[VSP_MAX_PORTNAME];
    WCHAR               PdoName[128];
    BOOLEAN             SerialCommWritten;

    WDFFILEOBJECT       AppFile;
    WDFFILEOBJECT       ControlFile;

    VSP_RING            Rx;     /* engine -> app */
    VSP_RING            Tx;     /* app -> engine */
    UCHAR               Prio[VSP_PRIO_SIZE];   /* immediate chars / auto XON/XOFF */
    ULONG               PrioCount;

    /* Settings as seen by the application */
    ULONG                   BaudRate;
    VSP_SERIAL_LINE_CONTROL LineControl;
    VSP_SERIAL_HANDFLOW     HandFlow;
    VSP_SERIAL_CHARS        Chars;
    VSP_SERIAL_TIMEOUTS     Timeouts;
    VSP_SERIAL_QUEUE_SIZE   QueueSize;
    UCHAR                   EscapeChar;

    ULONG               WaitMask;
    ULONG               EventHistory;
    ULONG               Errors;
    VSP_SERIALPERF_STATS Stats;

    BOOLEAN             DtrManual;
    BOOLEAN             RtsManual;
    BOOLEAN             Dtr;        /* effective */
    BOOLEAN             Rts;        /* effective */
    BOOLEAN             BreakOn;
    BOOLEAN             TxXoffHold;
    BOOLEAN             RxHold;
    BOOLEAN             RxXoffSent;
    BOOLEAN             LastTxHeld;
    ULONG               ModemStatus;    /* VSP_MSR_*, driven by engine */

    /* State channel */
    BOOLEAN             StateDirty;
    ULONG               ChangeCounter;
    ULONG               PurgeCounter;
    ULONG               OpenCounter;
    ULONG64             TxTotal;
    ULONG64             RxTotal;

    /* Queues */
    WDFQUEUE            AppReadQueue;
    WDFQUEUE            AppWriteQueue;
    WDFQUEUE            AppWaitQueue;
    WDFQUEUE            CtlReadQueue;
    WDFQUEUE            CtlWriteQueue;
    WDFQUEUE            CtlStateQueue;

    /* Current application read */
    WDFREQUEST          ReadCur;
    VSP_READ_MODE       ReadMode;
    ULONG               ReadInterval;
    BOOLEAN             ReadTotalArmed;
    ULONGLONG           ReadTotalDeadline;
    BOOLEAN             ReadIntervalArmed;
    ULONGLONG           ReadIntervalDeadline;
    WDFTIMER            ReadTotalTimer;
    WDFTIMER            ReadIntervalTimer;

    /* Current application write */
    WDFREQUEST          WriteCur;
    BOOLEAN             WriteArmed;
    ULONGLONG           WriteDeadline;
    WDFTIMER            WriteTimer;

    /* Current engine write */
    WDFREQUEST          CtlWriteCur;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, GetDeviceContext);

DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD EvtDeviceAdd;
EVT_WDF_OBJECT_CONTEXT_CLEANUP EvtDeviceContextCleanup;
EVT_WDF_DEVICE_FILE_CREATE EvtDeviceFileCreate;
EVT_WDF_FILE_CLEANUP EvtFileCleanup;
EVT_WDF_FILE_CLOSE EvtFileClose;
EVT_WDF_IO_QUEUE_IO_READ EvtIoRead;
EVT_WDF_IO_QUEUE_IO_WRITE EvtIoWrite;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL EvtIoDeviceControl;
EVT_WDF_REQUEST_CANCEL EvtRequestCancel;
EVT_WDF_REQUEST_IMPERSONATE EvtImpersonateCheckAdmin;
EVT_WDF_TIMER EvtReadTotalTimer;
EVT_WDF_TIMER EvtReadIntervalTimer;
EVT_WDF_TIMER EvtWriteTimer;
