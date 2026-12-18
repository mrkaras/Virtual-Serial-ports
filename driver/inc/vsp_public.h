/*
 * vsp_public.h - contract between the vsport driver and the user-mode engine.
 *
 * Every virtual port is one device node with two faces:
 *   - the COM face (\\.\COMx, GUID_DEVINTERFACE_COMPORT) that applications open,
 *   - the control face (GUID_DEVINTERFACE_VSP_CONTROL, reference string
 *     VSP_CONTROL_REFSTRING) that the engine opens to act as "the wire".
 *
 * On the control handle:
 *   ReadFile   returns bytes the application wrote to the COM port (its TX).
 *   WriteFile  delivers bytes to the application (its RX).
 *   IOCTLs     below expose line state / settings and let the engine drive
 *              the modem input lines (CTS/DSR/RI/DCD) the application sees.
 *
 * The C# mirror of this file is src/VirtualSerial.Core/Native/DriverProtocol.cs.
 * Keep them in sync.
 */
#pragma once

// {9C3E6E0B-8D1C-4E7F-9C59-2B0E5F3D7A11}
DEFINE_GUID(GUID_DEVINTERFACE_VSP_CONTROL,
    0x9c3e6e0b, 0x8d1c, 0x4e7f, 0x9c, 0x59, 0x2b, 0x0e, 0x5f, 0x3d, 0x7a, 0x11);

#define VSP_CONTROL_REFSTRING     L"VspControl"
#define VSP_HARDWARE_ID           L"VirtualSerial\\VSPort"
#define VSP_PORTNAME_VALUE        L"VspPortName"
#define VSP_PROTOCOL_VERSION      1

#define VSP_CTL_CODE(fn) CTL_CODE(0x0000001b /* FILE_DEVICE_SERIAL_PORT */, (fn), METHOD_BUFFERED, FILE_ANY_ACCESS)

#define IOCTL_VSP_GET_STATE       VSP_CTL_CODE(0x800) /* out: VSP_PORT_STATE */
#define IOCTL_VSP_WAIT_STATE      VSP_CTL_CODE(0x801) /* in: ULONG last counter, out: VSP_PORT_STATE */
#define IOCTL_VSP_SET_MODEM       VSP_CTL_CODE(0x802) /* in: VSP_SET_MODEM */
#define IOCTL_VSP_SIGNAL_ERRORS   VSP_CTL_CODE(0x803) /* in: ULONG SERIAL_ERROR_* */
#define IOCTL_VSP_GET_INFO        VSP_CTL_CODE(0x804) /* out: VSP_PORT_INFO */
#define IOCTL_VSP_PURGE           VSP_CTL_CODE(0x805) /* in: ULONG VSP_PURGE_* */

/* VSP_PORT_STATE.Flags */
#define VSP_FLAG_APP_OPEN   0x00000001
#define VSP_FLAG_DTR        0x00000002
#define VSP_FLAG_RTS        0x00000004
#define VSP_FLAG_BREAK      0x00000008
#define VSP_FLAG_TX_HELD    0x00000010
#define VSP_FLAG_RX_HOLD    0x00000020

/* Modem status bits (same values as SERIAL_MSR_*) */
#define VSP_MSR_CTS         0x10
#define VSP_MSR_DSR         0x20
#define VSP_MSR_RI          0x40
#define VSP_MSR_DCD         0x80

/* IOCTL_VSP_PURGE */
#define VSP_PURGE_TX        0x1   /* drop data the app wrote but the engine has not read */
#define VSP_PURGE_RX        0x2   /* drop data queued for the app to read */

typedef struct _VSP_PORT_STATE {
    ULONG   Size;               /* sizeof(VSP_PORT_STATE) */
    ULONG   ChangeCounter;
    ULONG   Flags;              /* VSP_FLAG_* */
    ULONG   BaudRate;
    UCHAR   WordLength;         /* 5..8 */
    UCHAR   Parity;             /* 0 none, 1 odd, 2 even, 3 mark, 4 space */
    UCHAR   StopBits;           /* 0 = 1, 1 = 1.5, 2 = 2 */
    UCHAR   Reserved0;
    ULONG   ControlHandShake;   /* SERIAL_HANDFLOW */
    ULONG   FlowReplace;
    LONG    XonLimit;
    LONG    XoffLimit;
    UCHAR   EofChar;            /* SERIAL_CHARS */
    UCHAR   ErrorChar;
    UCHAR   BreakChar;
    UCHAR   EventChar;
    UCHAR   XonChar;
    UCHAR   XoffChar;
    UCHAR   Reserved1[2];
    ULONG   ModemStatus;        /* VSP_MSR_* as currently driven by the engine */
    ULONG   TxQueued;           /* bytes written by app, not yet read by engine */
    ULONG   RxQueued;           /* bytes waiting for app to read */
    ULONG   PurgeCounter;
    ULONG   OpenCounter;
    ULONG64 TxTotal;
    ULONG64 RxTotal;
} VSP_PORT_STATE, *PVSP_PORT_STATE;   /* 80 bytes */

typedef struct _VSP_SET_MODEM {
    ULONG   Mask;               /* which VSP_MSR_* bits to change */
    ULONG   Value;
} VSP_SET_MODEM, *PVSP_SET_MODEM;

typedef struct _VSP_PORT_INFO {
    ULONG   ProtocolVersion;
    WCHAR   PortName[32];
} VSP_PORT_INFO, *PVSP_PORT_INFO;     /* 68 bytes */
