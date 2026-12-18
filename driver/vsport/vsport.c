/*
 * vsport.c - UMDF2 virtual serial port.
 *
 * Each device node is one virtual COM port. An application opens it as COMx
 * and sees a complete serial port (baud/line settings, handshake lines,
 * timeouts, wait masks, purge ...). The user-mode engine opens the control
 * face of the same device and supplies the "far end" of the wire: it reads
 * what the application transmits, writes what the application receives, and
 * drives the modem input lines. Everything else (pairing, splitting, TCP,
 * monitoring) lives in the engine.
 *
 * Concurrency: one critical section per device guards all state. Requests
 * in progress (current read / write) are owned by the driver and marked
 * cancelable; all other pending requests sit in manual queues.
 */

#include <initguid.h>
#include "vsport.h"

/* {86E0D1E0-8089-11D0-9CE4-08003E301F73} GUID_DEVINTERFACE_COMPORT */
DEFINE_GUID(VSP_GUID_DEVINTERFACE_COMPORT,
    0x86e0d1e0, 0x8089, 0x11d0, 0x9c, 0xe4, 0x08, 0x00, 0x3e, 0x30, 0x1f, 0x73);

#define VSP_MAX_TIMER_MS 0x7FFFFFFFull

/* ------------------------------------------------------------------------ */
/* Ring buffer                                                              */
/* ------------------------------------------------------------------------ */

static BOOLEAN RingInit(VSP_RING* r, ULONG size)
{
    r->Buffer = (PUCHAR)HeapAlloc(GetProcessHeap(), 0, size);
    r->Size = size;
    r->Head = 0;
    r->Count = 0;
    return r->Buffer != NULL;
}

static VOID RingRelease(VSP_RING* r)
{
    if (r->Buffer != NULL) {
        HeapFree(GetProcessHeap(), 0, r->Buffer);
        r->Buffer = NULL;
    }
}

static ULONG RingSpace(const VSP_RING* r) { return r->Size - r->Count; }
static VOID RingClear(VSP_RING* r) { r->Head = 0; r->Count = 0; }

static ULONG RingPut(VSP_RING* r, const UCHAR* data, ULONG len)
{
    ULONG n = min(len, RingSpace(r));
    ULONG tail = (r->Head + r->Count) % r->Size;
    ULONG first = min(n, r->Size - tail);
    if (n == 0) return 0;
    memcpy(r->Buffer + tail, data, first);
    if (n > first) memcpy(r->Buffer, data + first, n - first);
    r->Count += n;
    return n;
}

static BOOLEAN RingPutByte(VSP_RING* r, UCHAR b)
{
    if (RingSpace(r) == 0) return FALSE;
    r->Buffer[(r->Head + r->Count) % r->Size] = b;
    r->Count++;
    return TRUE;
}

static ULONG RingGet(VSP_RING* r, UCHAR* dst, ULONG len)
{
    ULONG n = min(len, r->Count);
    ULONG first = min(n, r->Size - r->Head);
    if (n == 0) return 0;
    memcpy(dst, r->Buffer + r->Head, first);
    if (n > first) memcpy(dst + first, r->Buffer, n - first);
    r->Head = (r->Head + n) % r->Size;
    r->Count -= n;
    if (r->Count == 0) r->Head = 0;
    return n;
}

/* ------------------------------------------------------------------------ */
/* Helpers                                                                  */
/* ------------------------------------------------------------------------ */

static PDEVICE_CONTEXT ContextFromFile(WDFFILEOBJECT f)
{
    return GetDeviceContext(WdfFileObjectGetDevice(f));
}

static VOID Lock(PDEVICE_CONTEXT c) { EnterCriticalSection(&c->Lock); }

static VOID FillState(PDEVICE_CONTEXT c, PVSP_PORT_STATE s);

static VOID NotifyStateWaiters(PDEVICE_CONTEXT c)
{
    WDFREQUEST r;
    c->StateDirty = FALSE;
    c->ChangeCounter++;
    if (c->ChangeCounter == 0) c->ChangeCounter = 1;
    while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(c->CtlStateQueue, &r))) {
        PVSP_PORT_STATE s = NULL;
        NTSTATUS st = WdfRequestRetrieveOutputBuffer(r, sizeof(VSP_PORT_STATE), (PVOID*)&s, NULL);
        if (NT_SUCCESS(st)) {
            FillState(c, s);
            WdfRequestCompleteWithInformation(r, STATUS_SUCCESS, sizeof(VSP_PORT_STATE));
        } else {
            WdfRequestComplete(r, st);
        }
    }
}

static VOID Unlock(PDEVICE_CONTEXT c)
{
    if (c->StateDirty) NotifyStateWaiters(c);
    LeaveCriticalSection(&c->Lock);
}

static VOID DrainQueue(WDFQUEUE q, NTSTATUS status)
{
    WDFREQUEST r;
    while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(q, &r))) {
        WdfRequestCompleteWithInformation(r, status, 0);
    }
}

/* Completes a driver-owned, cancelable request held in *slot. */
static VOID CompleteCurrent(WDFREQUEST* slot, NTSTATUS status)
{
    WDFREQUEST r = *slot;
    *slot = NULL;
    if (r == NULL) return;
    if (WdfRequestUnmarkCancelable(r) != STATUS_CANCELLED) {
        WdfRequestCompleteWithInformation(r, status, GetRequestContext(r)->Done);
    }
    /* else: EvtRequestCancel is pending and will complete it. */
}

/* Pulls the next request from a manual queue and makes it driver-owned. */
static BOOLEAN TakeNext(WDFQUEUE q, WDFREQUEST* slot)
{
    for (;;) {
        WDFREQUEST r;
        if (!NT_SUCCESS(WdfIoQueueRetrieveNextRequest(q, &r))) return FALSE;
        GetRequestContext(r)->Done = 0;
        if (NT_SUCCESS(WdfRequestMarkCancelableEx(r, EvtRequestCancel))) {
            *slot = r;
            return TRUE;
        }
        WdfRequestComplete(r, STATUS_CANCELLED);
    }
}

static VOID ArmTimer(WDFTIMER t, BOOLEAN* armed, ULONGLONG* deadline, ULONGLONG ms)
{
    if (ms > VSP_MAX_TIMER_MS) ms = VSP_MAX_TIMER_MS;
    if (ms == 0) ms = 1;
    *armed = TRUE;
    *deadline = GetTickCount64() + ms;
    WdfTimerStart(t, WDF_REL_TIMEOUT_IN_MS(ms));
}

static BOOLEAN TxHeld(PDEVICE_CONTEXT c)
{
    ULONG hs = c->HandFlow.ControlHandShake;
    if (c->BreakOn) return TRUE;
    if ((hs & VSP_SERIAL_CTS_HANDSHAKE) && !(c->ModemStatus & VSP_MSR_CTS)) return TRUE;
    if ((hs & VSP_SERIAL_DSR_HANDSHAKE) && !(c->ModemStatus & VSP_MSR_DSR)) return TRUE;
    if ((hs & VSP_SERIAL_DCD_HANDSHAKE) && !(c->ModemStatus & VSP_MSR_DCD)) return TRUE;
    if (c->TxXoffHold) return TRUE;
    return FALSE;
}

static ULONG HoldReasons(PDEVICE_CONTEXT c)
{
    ULONG hs = c->HandFlow.ControlHandShake;
    ULONG r = 0;
    if ((hs & VSP_SERIAL_CTS_HANDSHAKE) && !(c->ModemStatus & VSP_MSR_CTS)) r |= VSP_SERIAL_TX_WAITING_FOR_CTS;
    if ((hs & VSP_SERIAL_DSR_HANDSHAKE) && !(c->ModemStatus & VSP_MSR_DSR)) r |= VSP_SERIAL_TX_WAITING_FOR_DSR;
    if ((hs & VSP_SERIAL_DCD_HANDSHAKE) && !(c->ModemStatus & VSP_MSR_DCD)) r |= VSP_SERIAL_TX_WAITING_FOR_DCD;
    if (c->TxXoffHold) r |= VSP_SERIAL_TX_WAITING_FOR_XON;
    if (c->RxXoffSent) r |= VSP_SERIAL_TX_WAITING_XOFF_SENT;
    if (c->BreakOn) r |= VSP_SERIAL_TX_WAITING_ON_BREAK;
    return r;
}

static VOID FillState(PDEVICE_CONTEXT c, PVSP_PORT_STATE s)
{
    ZeroMemory(s, sizeof(*s));
    s->Size = sizeof(*s);
    s->ChangeCounter = c->ChangeCounter;
    if (c->AppFile != NULL) s->Flags |= VSP_FLAG_APP_OPEN;
    if (c->Dtr) s->Flags |= VSP_FLAG_DTR;
    if (c->Rts) s->Flags |= VSP_FLAG_RTS;
    if (c->BreakOn) s->Flags |= VSP_FLAG_BREAK;
    if (TxHeld(c)) s->Flags |= VSP_FLAG_TX_HELD;
    if (c->RxHold) s->Flags |= VSP_FLAG_RX_HOLD;
    s->BaudRate = c->BaudRate;
    s->WordLength = c->LineControl.WordLength;
    s->Parity = c->LineControl.Parity;
    s->StopBits = c->LineControl.StopBits;
    s->ControlHandShake = c->HandFlow.ControlHandShake;
    s->FlowReplace = c->HandFlow.FlowReplace;
    s->XonLimit = c->HandFlow.XonLimit;
    s->XoffLimit = c->HandFlow.XoffLimit;
    s->EofChar = c->Chars.EofChar;
    s->ErrorChar = c->Chars.ErrorChar;
    s->BreakChar = c->Chars.BreakChar;
    s->EventChar = c->Chars.EventChar;
    s->XonChar = c->Chars.XonChar;
    s->XoffChar = c->Chars.XoffChar;
    s->ModemStatus = c->ModemStatus;
    s->TxQueued = c->Tx.Count + c->PrioCount;
    s->RxQueued = c->Rx.Count;
    s->PurgeCounter = c->PurgeCounter;
    s->OpenCounter = c->OpenCounter;
    s->TxTotal = c->TxTotal;
    s->RxTotal = c->RxTotal;
}

static VOID RaiseEvents(PDEVICE_CONTEXT c, ULONG events)
{
    WDFREQUEST r;
    events &= c->WaitMask;
    if (events == 0) return;
    c->EventHistory |= events;
    if (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(c->AppWaitQueue, &r))) {
        ULONG* out = NULL;
        NTSTATUS st = WdfRequestRetrieveOutputBuffer(r, sizeof(ULONG), (PVOID*)&out, NULL);
        if (NT_SUCCESS(st)) {
            *out = c->EventHistory;
            c->EventHistory = 0;
            WdfRequestCompleteWithInformation(r, STATUS_SUCCESS, sizeof(ULONG));
        } else {
            WdfRequestComplete(r, st);
        }
    }
}

static VOID PrioAdd(PDEVICE_CONTEXT c, UCHAR b)
{
    if (c->PrioCount < VSP_PRIO_SIZE) c->Prio[c->PrioCount++] = b;
}

static LONG ClampLimit(LONG v, ULONG size)
{
    if (v < 0) return 0;
    if ((ULONG)v > size) return (LONG)size;
    return v;
}

/*
 * Recomputes receive flow control (RxHold), automatic XON/XOFF, and the
 * effective DTR/RTS lines. Returns TRUE if it queued priority bytes.
 */
static BOOLEAN UpdateFlowLines(PDEVICE_CONTEXT c)
{
    BOOLEAN more = FALSE;
    ULONG hs = c->HandFlow.ControlHandShake;
    ULONG fr = c->HandFlow.FlowReplace;
    BOOLEAN rxFlow = ((hs & VSP_SERIAL_DTR_MASK) == VSP_SERIAL_DTR_HANDSHAKE) ||
                     ((fr & VSP_SERIAL_RTS_MASK) == VSP_SERIAL_RTS_HANDSHAKE) ||
                     ((fr & VSP_SERIAL_AUTO_RECEIVE) != 0);
    BOOLEAN oldHold = c->RxHold;
    BOOLEAN dtr, rts, held;

    if (!rxFlow || c->AppFile == NULL) {
        c->RxHold = FALSE;
    } else {
        LONG xoff = ClampLimit(c->HandFlow.XoffLimit, c->Rx.Size);
        LONG xon = ClampLimit(c->HandFlow.XonLimit, c->Rx.Size);
        if (!c->RxHold && (LONG)RingSpace(&c->Rx) < xoff) c->RxHold = TRUE;
        else if (c->RxHold && (LONG)c->Rx.Count <= xon) c->RxHold = FALSE;
    }
    if (oldHold != c->RxHold) c->StateDirty = TRUE;

    if ((fr & VSP_SERIAL_AUTO_RECEIVE) && c->AppFile != NULL) {
        if (c->RxHold != c->RxXoffSent) {
            PrioAdd(c, c->RxHold ? c->Chars.XoffChar : c->Chars.XonChar);
            c->RxXoffSent = c->RxHold;
            more = TRUE;
        }
    } else {
        c->RxXoffSent = FALSE;
    }

    switch (hs & VSP_SERIAL_DTR_MASK) {
    case VSP_SERIAL_DTR_HANDSHAKE: dtr = !c->RxHold; break;
    default: dtr = c->DtrManual; break;
    }
    switch (fr & VSP_SERIAL_RTS_MASK) {
    case VSP_SERIAL_RTS_HANDSHAKE: rts = !c->RxHold; break;
    case VSP_SERIAL_TRANSMIT_TOGGLE: rts = (c->Tx.Count != 0 || c->PrioCount != 0 || c->WriteCur != NULL); break;
    default: rts = c->RtsManual; break;
    }
    if (c->AppFile == NULL) { dtr = FALSE; rts = FALSE; }
    if (dtr != c->Dtr || rts != c->Rts) {
        c->Dtr = dtr;
        c->Rts = rts;
        c->StateDirty = TRUE;
    }
    held = TxHeld(c);
    if (held != c->LastTxHeld) {
        c->LastTxHeld = held;
        c->StateDirty = TRUE;
    }
    return more;
}

/* ------------------------------------------------------------------------ */
/* Data movement                                                            */
/* ------------------------------------------------------------------------ */

static VOID StartRead(PDEVICE_CONTEXT c)
{
    WDF_REQUEST_PARAMETERS p;
    VSP_SERIAL_TIMEOUTS* t = &c->Timeouts;
    size_t len;

    WDF_REQUEST_PARAMETERS_INIT(&p);
    WdfRequestGetParameters(c->ReadCur, &p);
    len = p.Parameters.Read.Length;

    c->ReadTotalArmed = FALSE;
    c->ReadIntervalArmed = FALSE;
    c->ReadInterval = 0;

    if (t->ReadIntervalTimeout == MAXULONG && t->ReadTotalTimeoutMultiplier == 0 &&
        t->ReadTotalTimeoutConstant == 0) {
        c->ReadMode = VspReadImmediate;
    } else if (t->ReadIntervalTimeout == MAXULONG && t->ReadTotalTimeoutMultiplier == MAXULONG &&
               t->ReadTotalTimeoutConstant > 0 && t->ReadTotalTimeoutConstant < MAXULONG) {
        c->ReadMode = VspReadAny;
        ArmTimer(c->ReadTotalTimer, &c->ReadTotalArmed, &c->ReadTotalDeadline, t->ReadTotalTimeoutConstant);
    } else {
        ULONGLONG total = (ULONGLONG)t->ReadTotalTimeoutMultiplier * (ULONGLONG)len +
                          (ULONGLONG)t->ReadTotalTimeoutConstant;
        c->ReadMode = VspReadNormal;
        if (total != 0) {
            ArmTimer(c->ReadTotalTimer, &c->ReadTotalArmed, &c->ReadTotalDeadline, total);
        }
        if (t->ReadIntervalTimeout != 0 && t->ReadIntervalTimeout != MAXULONG) {
            c->ReadInterval = t->ReadIntervalTimeout;
        }
    }
}

static BOOLEAN ServiceAppReads(PDEVICE_CONTEXT c)
{
    BOOLEAN progress = FALSE;
    for (;;) {
        PUCHAR buf = NULL;
        size_t len = 0;
        PREQUEST_CONTEXT rc;
        ULONG n;
        BOOLEAN done;

        if (c->ReadCur == NULL) {
            if (!TakeNext(c->AppReadQueue, &c->ReadCur)) {
                c->ReadTotalArmed = FALSE;
                c->ReadIntervalArmed = FALSE;
                return progress;
            }
            StartRead(c);
        }
        if (!NT_SUCCESS(WdfRequestRetrieveOutputBuffer(c->ReadCur, 1, (PVOID*)&buf, &len))) {
            c->ReadTotalArmed = c->ReadIntervalArmed = FALSE;
            CompleteCurrent(&c->ReadCur, STATUS_INVALID_PARAMETER);
            progress = TRUE;
            continue;
        }
        if (len > MAXULONG) len = MAXULONG;
        rc = GetRequestContext(c->ReadCur);
        n = RingGet(&c->Rx, buf + rc->Done, (ULONG)len - rc->Done);
        if (n != 0) {
            rc->Done += n;
            c->Stats.ReceivedCount += n;
            progress = TRUE;
            if (c->ReadMode == VspReadNormal && c->ReadInterval != 0) {
                ArmTimer(c->ReadIntervalTimer, &c->ReadIntervalArmed, &c->ReadIntervalDeadline, c->ReadInterval);
            }
        }
        switch (c->ReadMode) {
        case VspReadImmediate: done = TRUE; break;
        case VspReadAny: done = rc->Done != 0; break;
        default: done = rc->Done == (ULONG)len; break;
        }
        if (!done) return progress;
        c->ReadTotalArmed = FALSE;
        c->ReadIntervalArmed = FALSE;
        CompleteCurrent(&c->ReadCur, STATUS_SUCCESS);
        progress = TRUE;
    }
}

static VOID StartWrite(PDEVICE_CONTEXT c)
{
    WDF_REQUEST_PARAMETERS p;
    ULONGLONG total;
    WDF_REQUEST_PARAMETERS_INIT(&p);
    WdfRequestGetParameters(c->WriteCur, &p);
    total = (ULONGLONG)c->Timeouts.WriteTotalTimeoutMultiplier * (ULONGLONG)p.Parameters.Write.Length +
            (ULONGLONG)c->Timeouts.WriteTotalTimeoutConstant;
    c->WriteArmed = FALSE;
    if (total != 0) {
        ArmTimer(c->WriteTimer, &c->WriteArmed, &c->WriteDeadline, total);
    }
}

static BOOLEAN ServiceAppWrites(PDEVICE_CONTEXT c)
{
    BOOLEAN progress = FALSE;
    for (;;) {
        PUCHAR buf = NULL;
        size_t len = 0;
        PREQUEST_CONTEXT rc;

        if (c->WriteCur == NULL) {
            if (!TakeNext(c->AppWriteQueue, &c->WriteCur)) {
                c->WriteArmed = FALSE;
                return progress;
            }
            StartWrite(c);
        }
        if (!NT_SUCCESS(WdfRequestRetrieveInputBuffer(c->WriteCur, 1, (PVOID*)&buf, &len))) {
            c->WriteArmed = FALSE;
            CompleteCurrent(&c->WriteCur, STATUS_INVALID_PARAMETER);
            progress = TRUE;
            continue;
        }
        if (len > MAXULONG) len = MAXULONG;
        rc = GetRequestContext(c->WriteCur);
        if (c->ControlFile == NULL) {
            /* Nothing attached to the far end: the data falls off the wire. */
            c->Stats.TransmittedCount += (ULONG)len - rc->Done;
            rc->Done = (ULONG)len;
            progress = TRUE;
            RaiseEvents(c, VSP_SERIAL_EV_TXEMPTY);
        } else {
            ULONG n = RingPut(&c->Tx, buf + rc->Done, (ULONG)len - rc->Done);
            if (n != 0) {
                rc->Done += n;
                c->Stats.TransmittedCount += n;
                progress = TRUE;
            }
        }
        if (rc->Done < (ULONG)len) return progress;
        c->WriteArmed = FALSE;
        CompleteCurrent(&c->WriteCur, STATUS_SUCCESS);
        progress = TRUE;
    }
}

static BOOLEAN ServiceCtlReads(PDEVICE_CONTEXT c)
{
    BOOLEAN progress = FALSE;
    for (;;) {
        BOOLEAN held = TxHeld(c);
        BOOLEAN prioOk = !c->BreakOn && c->PrioCount != 0;
        WDFREQUEST r;
        PUCHAR buf = NULL;
        size_t len = 0;
        ULONG n = 0;
        NTSTATUS st;

        if (!prioOk && (held || c->Tx.Count == 0)) break;
        if (!NT_SUCCESS(WdfIoQueueRetrieveNextRequest(c->CtlReadQueue, &r))) break;
        st = WdfRequestRetrieveOutputBuffer(r, 1, (PVOID*)&buf, &len);
        if (!NT_SUCCESS(st)) {
            WdfRequestComplete(r, st);
            continue;
        }
        if (len > MAXULONG) len = MAXULONG;
        if (prioOk) {
            ULONG k = min(c->PrioCount, (ULONG)len);
            memcpy(buf, c->Prio, k);
            memmove(c->Prio, c->Prio + k, c->PrioCount - k);
            c->PrioCount -= k;
            n = k;
        }
        if (!held) n += RingGet(&c->Tx, buf + n, (ULONG)len - n);
        c->TxTotal += n;
        WdfRequestCompleteWithInformation(r, STATUS_SUCCESS, n);
        progress = TRUE;
        if (c->Tx.Count == 0 && c->PrioCount == 0) RaiseEvents(c, VSP_SERIAL_EV_TXEMPTY);
    }
    return progress;
}

static BOOLEAN ServiceCtlWrites(PDEVICE_CONTEXT c)
{
    BOOLEAN progress = FALSE;
    for (;;) {
        PUCHAR buf = NULL;
        size_t len = 0;
        PREQUEST_CONTEXT rc;
        ULONG events = 0;

        if (c->CtlWriteCur == NULL) {
            if (!TakeNext(c->CtlWriteQueue, &c->CtlWriteCur)) return progress;
        }
        if (!NT_SUCCESS(WdfRequestRetrieveInputBuffer(c->CtlWriteCur, 1, (PVOID*)&buf, &len))) {
            CompleteCurrent(&c->CtlWriteCur, STATUS_INVALID_PARAMETER);
            progress = TRUE;
            continue;
        }
        if (len > MAXULONG) len = MAXULONG;
        rc = GetRequestContext(c->CtlWriteCur);

        while (rc->Done < (ULONG)len) {
            UCHAR b = buf[rc->Done];
            ULONG fr = c->HandFlow.FlowReplace;
            if (c->AppFile == NULL) {           /* nobody listening */
                rc->Done = (ULONG)len;
                progress = TRUE;
                break;
            }
            if ((c->HandFlow.ControlHandShake & VSP_SERIAL_DSR_SENSITIVITY) &&
                !(c->ModemStatus & VSP_MSR_DSR)) {
                rc->Done++;
                progress = TRUE;
                continue;
            }
            if ((fr & VSP_SERIAL_AUTO_TRANSMIT) && (b == c->Chars.XoffChar || b == c->Chars.XonChar)) {
                c->TxXoffHold = (b == c->Chars.XoffChar);
                rc->Done++;
                progress = TRUE;
                continue;
            }
            if ((fr & VSP_SERIAL_NULL_STRIPPING) && b == 0) {
                rc->Done++;
                progress = TRUE;
                continue;
            }
            if (!RingPutByte(&c->Rx, b)) break;
            rc->Done++;
            c->RxTotal++;
            progress = TRUE;
            events |= VSP_SERIAL_EV_RXCHAR;
            if (b == c->Chars.EventChar) events |= VSP_SERIAL_EV_RXFLAG;
        }
        if (events != 0) {
            if (c->Rx.Count >= (c->Rx.Size / 10) * 8) events |= VSP_SERIAL_EV_RX80FULL;
            RaiseEvents(c, events);
        }
        if (rc->Done < (ULONG)len) return progress;
        CompleteCurrent(&c->CtlWriteCur, STATUS_SUCCESS);
        progress = TRUE;
    }
}

/* Moves data until nothing more can move. Call with the lock held. */
static VOID Pump(PDEVICE_CONTEXT c)
{
    int i;
    for (i = 0; i < 10000; i++) {
        BOOLEAN p = FALSE;
        p |= ServiceAppWrites(c);
        p |= ServiceCtlReads(c);
        p |= ServiceCtlWrites(c);
        p |= ServiceAppReads(c);
        p |= UpdateFlowLines(c);
        if (!p) break;
    }
}

/* ------------------------------------------------------------------------ */
/* Timers and cancellation                                                  */
/* ------------------------------------------------------------------------ */

static BOOLEAN TimerDue(WDFTIMER t, ULONGLONG deadline)
{
    ULONGLONG now = GetTickCount64();
    if (now + 1 < deadline) {
        WdfTimerStart(t, WDF_REL_TIMEOUT_IN_MS(deadline - now));
        return FALSE;
    }
    return TRUE;
}

VOID EvtReadTotalTimer(_In_ WDFTIMER Timer)
{
    PDEVICE_CONTEXT c = GetDeviceContext(WdfTimerGetParentObject(Timer));
    Lock(c);
    if (c->ReadCur != NULL && c->ReadTotalArmed && TimerDue(Timer, c->ReadTotalDeadline)) {
        c->ReadTotalArmed = FALSE;
        c->ReadIntervalArmed = FALSE;
        CompleteCurrent(&c->ReadCur, STATUS_TIMEOUT);
        Pump(c);
    }
    Unlock(c);
}

VOID EvtReadIntervalTimer(_In_ WDFTIMER Timer)
{
    PDEVICE_CONTEXT c = GetDeviceContext(WdfTimerGetParentObject(Timer));
    Lock(c);
    if (c->ReadCur != NULL && c->ReadIntervalArmed && TimerDue(Timer, c->ReadIntervalDeadline)) {
        c->ReadTotalArmed = FALSE;
        c->ReadIntervalArmed = FALSE;
        CompleteCurrent(&c->ReadCur, STATUS_TIMEOUT);
        Pump(c);
    }
    Unlock(c);
}

VOID EvtWriteTimer(_In_ WDFTIMER Timer)
{
    PDEVICE_CONTEXT c = GetDeviceContext(WdfTimerGetParentObject(Timer));
    Lock(c);
    if (c->WriteCur != NULL && c->WriteArmed && TimerDue(Timer, c->WriteDeadline)) {
        c->WriteArmed = FALSE;
        CompleteCurrent(&c->WriteCur, STATUS_TIMEOUT);
        Pump(c);
    }
    Unlock(c);
}

VOID EvtRequestCancel(_In_ WDFREQUEST Request)
{
    WDFFILEOBJECT f = WdfRequestGetFileObject(Request);
    PDEVICE_CONTEXT c = ContextFromFile(f);
    ULONG done;

    Lock(c);
    if (c->ReadCur == Request) {
        c->ReadCur = NULL;
        c->ReadTotalArmed = FALSE;
        c->ReadIntervalArmed = FALSE;
    }
    if (c->WriteCur == Request) {
        c->WriteCur = NULL;
        c->WriteArmed = FALSE;
    }
    if (c->CtlWriteCur == Request) {
        c->CtlWriteCur = NULL;
    }
    done = GetRequestContext(Request)->Done;
    WdfRequestCompleteWithInformation(Request, STATUS_CANCELLED, done);
    Pump(c);
    Unlock(c);
}

/* ------------------------------------------------------------------------ */
/* File objects                                                             */
/* ------------------------------------------------------------------------ */

static BOOLEAN NameIsControl(PCUNICODE_STRING name)
{
    size_t want = wcslen(VSP_CONTROL_REFSTRING);
    size_t have = name->Length / sizeof(WCHAR);
    if (have < want) return FALSE;
    if (_wcsnicmp(name->Buffer + (have - want), VSP_CONTROL_REFSTRING, want) != 0) return FALSE;
    /* Allow optional leading separators only. */
    {
        size_t i;
        for (i = 0; i < have - want; i++) {
            if (name->Buffer[i] != L'\\' && name->Buffer[i] != L'/') return FALSE;
        }
    }
    return TRUE;
}

VOID EvtImpersonateCheckAdmin(_In_ WDFREQUEST Request, _In_opt_ PVOID Context)
{
    BOOLEAN* result = (BOOLEAN*)Context;
    SID_IDENTIFIER_AUTHORITY nt = SECURITY_NT_AUTHORITY;
    PSID sid = NULL;
    BOOL member = FALSE;
    UNREFERENCED_PARAMETER(Request);

    if (result == NULL) return;
    *result = FALSE;
    if (AllocateAndInitializeSid(&nt, 2, SECURITY_BUILTIN_DOMAIN_RID, DOMAIN_ALIAS_RID_ADMINS,
                                 0, 0, 0, 0, 0, 0, &sid)) {
        if (CheckTokenMembership(NULL, sid, &member) && member) *result = TRUE;
        FreeSid(sid);
    }
    if (*result) return;
    sid = NULL;
    member = FALSE;
    if (AllocateAndInitializeSid(&nt, 1, SECURITY_LOCAL_SYSTEM_RID, 0, 0, 0, 0, 0, 0, 0, &sid)) {
        if (CheckTokenMembership(NULL, sid, &member) && member) *result = TRUE;
        FreeSid(sid);
    }
}

static VOID AppOpened(PDEVICE_CONTEXT c, WDFFILEOBJECT f)
{
    c->AppFile = f;
    c->OpenCounter++;
    RingClear(&c->Rx);
    RingClear(&c->Tx);
    c->PrioCount = 0;
    c->Errors = 0;
    c->WaitMask = 0;
    c->EventHistory = 0;
    c->BreakOn = FALSE;
    c->TxXoffHold = FALSE;
    c->RxHold = FALSE;
    c->RxXoffSent = FALSE;
    ZeroMemory(&c->Stats, sizeof(c->Stats));
    c->DtrManual = (c->HandFlow.ControlHandShake & VSP_SERIAL_DTR_MASK) == VSP_SERIAL_DTR_CONTROL;
    c->RtsManual = (c->HandFlow.FlowReplace & VSP_SERIAL_RTS_MASK) == VSP_SERIAL_RTS_CONTROL;
    c->StateDirty = TRUE;
    Pump(c);
}

static VOID AppClosed(PDEVICE_CONTEXT c)
{
    c->AppFile = NULL;
    c->ReadTotalArmed = c->ReadIntervalArmed = FALSE;
    c->WriteArmed = FALSE;
    CompleteCurrent(&c->ReadCur, STATUS_CANCELLED);
    CompleteCurrent(&c->WriteCur, STATUS_CANCELLED);
    DrainQueue(c->AppReadQueue, STATUS_CANCELLED);
    DrainQueue(c->AppWriteQueue, STATUS_CANCELLED);
    DrainQueue(c->AppWaitQueue, STATUS_CANCELLED);
    RingClear(&c->Rx);
    RingClear(&c->Tx);
    c->PrioCount = 0;
    c->BreakOn = FALSE;
    c->TxXoffHold = FALSE;
    c->RxHold = FALSE;
    c->RxXoffSent = FALSE;
    c->WaitMask = 0;
    c->EventHistory = 0;
    c->Errors = 0;
    c->StateDirty = TRUE;
    Pump(c);
}

static VOID SetModemStatus(PDEVICE_CONTEXT c, ULONG newStatus)
{
    ULONG old = c->ModemStatus;
    ULONG changed;
    ULONG ev = 0;
    newStatus &= (VSP_MSR_CTS | VSP_MSR_DSR | VSP_MSR_RI | VSP_MSR_DCD);
    changed = old ^ newStatus;
    if (changed == 0) return;
    c->ModemStatus = newStatus;
    if (changed & VSP_MSR_CTS) ev |= VSP_SERIAL_EV_CTS;
    if (changed & VSP_MSR_DSR) ev |= VSP_SERIAL_EV_DSR;
    if (changed & VSP_MSR_DCD) ev |= VSP_SERIAL_EV_RLSD;
    if ((changed & VSP_MSR_RI) && (newStatus & VSP_MSR_RI)) ev |= VSP_SERIAL_EV_RING;
    c->StateDirty = TRUE;
    if (c->AppFile != NULL) RaiseEvents(c, ev);
}

static VOID ControlClosed(PDEVICE_CONTEXT c)
{
    c->ControlFile = NULL;
    CompleteCurrent(&c->CtlWriteCur, STATUS_CANCELLED);
    DrainQueue(c->CtlReadQueue, STATUS_CANCELLED);
    DrainQueue(c->CtlWriteQueue, STATUS_CANCELLED);
    DrainQueue(c->CtlStateQueue, STATUS_CANCELLED);
    RingClear(&c->Tx);
    c->PrioCount = 0;
    SetModemStatus(c, 0);
    c->StateDirty = TRUE;
    Pump(c);
}

VOID EvtDeviceFileCreate(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request, _In_ WDFFILEOBJECT FileObject)
{
    PDEVICE_CONTEXT c = GetDeviceContext(Device);
    PFILE_CONTEXT fc = GetFileContext(FileObject);
    PUNICODE_STRING name = WdfFileObjectGetFileName(FileObject);
    BOOLEAN isControl = FALSE;
    NTSTATUS st = STATUS_SUCCESS;

    fc->IsControl = FALSE;
    fc->Accepted = FALSE;

    if (name != NULL && name->Length != 0 && name->Buffer != NULL) {
        if (!NameIsControl(name)) {
            WdfRequestComplete(Request, STATUS_OBJECT_NAME_NOT_FOUND);
            return;
        }
        isControl = TRUE;
    }

    if (isControl) {
        BOOLEAN admin = FALSE;
        st = WdfRequestImpersonate(Request, SecurityImpersonation, EvtImpersonateCheckAdmin, &admin);
        if (!NT_SUCCESS(st) || !admin) {
            VSP_TRACE("control open refused: caller is not an administrator");
            WdfRequestComplete(Request, STATUS_ACCESS_DENIED);
            return;
        }
    }

    Lock(c);
    if (isControl) {
        if (c->ControlFile != NULL) {
            st = STATUS_ACCESS_DENIED;
        } else {
            c->ControlFile = FileObject;
            fc->IsControl = TRUE;
            fc->Accepted = TRUE;
            c->StateDirty = TRUE;
            Pump(c);
            st = STATUS_SUCCESS;
        }
    } else {
        if (c->AppFile != NULL) {
            st = STATUS_ACCESS_DENIED;  /* COM ports are exclusive */
        } else {
            fc->Accepted = TRUE;
            AppOpened(c, FileObject);
            st = STATUS_SUCCESS;
        }
    }
    Unlock(c);
    WdfRequestComplete(Request, st);
}

VOID EvtFileCleanup(_In_ WDFFILEOBJECT FileObject)
{
    PFILE_CONTEXT fc = GetFileContext(FileObject);
    PDEVICE_CONTEXT c;
    if (!fc->Accepted) return;
    c = ContextFromFile(FileObject);
    Lock(c);
    if (FileObject == c->AppFile) AppClosed(c);
    else if (FileObject == c->ControlFile) ControlClosed(c);
    fc->Accepted = FALSE;
    Unlock(c);
}

VOID EvtFileClose(_In_ WDFFILEOBJECT FileObject)
{
    UNREFERENCED_PARAMETER(FileObject);
}

/* ------------------------------------------------------------------------ */
/* Read / write dispatch                                                    */
/* ------------------------------------------------------------------------ */

static PFILE_CONTEXT RequestFile(WDFREQUEST r)
{
    WDFFILEOBJECT f = WdfRequestGetFileObject(r);
    if (f == NULL) return NULL;
    return GetFileContext(f);
}

VOID EvtIoRead(_In_ WDFQUEUE Queue, _In_ WDFREQUEST Request, _In_ size_t Length)
{
    PDEVICE_CONTEXT c = GetDeviceContext(WdfIoQueueGetDevice(Queue));
    PFILE_CONTEXT fc = RequestFile(Request);
    NTSTATUS st;

    if (fc == NULL || !fc->Accepted) {
        WdfRequestComplete(Request, STATUS_INVALID_DEVICE_REQUEST);
        return;
    }
    if (Length == 0) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
        return;
    }
    Lock(c);
    st = WdfRequestForwardToIoQueue(Request, fc->IsControl ? c->CtlReadQueue : c->AppReadQueue);
    if (NT_SUCCESS(st)) Pump(c);
    Unlock(c);
    if (!NT_SUCCESS(st)) WdfRequestComplete(Request, st);
}

VOID EvtIoWrite(_In_ WDFQUEUE Queue, _In_ WDFREQUEST Request, _In_ size_t Length)
{
    PDEVICE_CONTEXT c = GetDeviceContext(WdfIoQueueGetDevice(Queue));
    PFILE_CONTEXT fc = RequestFile(Request);
    NTSTATUS st;

    if (fc == NULL || !fc->Accepted) {
        WdfRequestComplete(Request, STATUS_INVALID_DEVICE_REQUEST);
        return;
    }
    if (Length == 0) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
        return;
    }
    Lock(c);
    st = WdfRequestForwardToIoQueue(Request, fc->IsControl ? c->CtlWriteQueue : c->AppWriteQueue);
    if (NT_SUCCESS(st)) Pump(c);
    Unlock(c);
    if (!NT_SUCCESS(st)) WdfRequestComplete(Request, st);
}

/* ------------------------------------------------------------------------ */
/* IOCTLs                                                                   */
/* ------------------------------------------------------------------------ */

#define GET_IN(T, var)                                                          \
    st = WdfRequestRetrieveInputBuffer(Request, sizeof(T), (PVOID*)&(var), NULL); \
    if (!NT_SUCCESS(st)) break;

#define GET_OUT(T, var)                                                         \
    st = WdfRequestRetrieveOutputBuffer(Request, sizeof(T), (PVOID*)&(var), NULL);\
    if (!NT_SUCCESS(st)) break;                                                 \
    info = sizeof(T);

static VOID PurgeApp(PDEVICE_CONTEXT c, ULONG flags)
{
    if (flags & VSP_SERIAL_PURGE_TXABORT) {
        c->WriteArmed = FALSE;
        CompleteCurrent(&c->WriteCur, STATUS_CANCELLED);
        DrainQueue(c->AppWriteQueue, STATUS_CANCELLED);
    }
    if (flags & VSP_SERIAL_PURGE_RXABORT) {
        c->ReadTotalArmed = c->ReadIntervalArmed = FALSE;
        CompleteCurrent(&c->ReadCur, STATUS_CANCELLED);
        DrainQueue(c->AppReadQueue, STATUS_CANCELLED);
    }
    if (flags & VSP_SERIAL_PURGE_TXCLEAR) {
        RingClear(&c->Tx);
        c->PrioCount = 0;
    }
    if (flags & VSP_SERIAL_PURGE_RXCLEAR) {
        RingClear(&c->Rx);
    }
    c->PurgeCounter++;
    c->StateDirty = TRUE;
}

static VOID ApplyHandFlow(PDEVICE_CONTEXT c, const VSP_SERIAL_HANDFLOW* hf)
{
    ULONG oldDtr = c->HandFlow.ControlHandShake & VSP_SERIAL_DTR_MASK;
    ULONG oldRts = c->HandFlow.FlowReplace & VSP_SERIAL_RTS_MASK;
    c->HandFlow = *hf;
    if ((hf->ControlHandShake & VSP_SERIAL_DTR_MASK) != oldDtr) {
        if ((hf->ControlHandShake & VSP_SERIAL_DTR_MASK) == VSP_SERIAL_DTR_CONTROL) c->DtrManual = TRUE;
        else if ((hf->ControlHandShake & VSP_SERIAL_DTR_MASK) == 0) c->DtrManual = FALSE;
    }
    if ((hf->FlowReplace & VSP_SERIAL_RTS_MASK) != oldRts) {
        if ((hf->FlowReplace & VSP_SERIAL_RTS_MASK) == VSP_SERIAL_RTS_CONTROL) c->RtsManual = TRUE;
        else if ((hf->FlowReplace & VSP_SERIAL_RTS_MASK) == 0) c->RtsManual = FALSE;
    }
    if (!(hf->FlowReplace & VSP_SERIAL_AUTO_TRANSMIT)) c->TxXoffHold = FALSE;
    c->StateDirty = TRUE;
}

static VOID AppIoctl(PDEVICE_CONTEXT c, WDFREQUEST Request, ULONG code)
{
    NTSTATUS st = STATUS_SUCCESS;
    ULONG_PTR info = 0;
    BOOLEAN pending = FALSE;

    switch (code) {
    case VSP_IOCTL_SERIAL_SET_BAUD_RATE: {
        VSP_SERIAL_BAUD_RATE* p = NULL;
        GET_IN(VSP_SERIAL_BAUD_RATE, p);
        if (p->BaudRate == 0) { st = STATUS_INVALID_PARAMETER; break; }
        if (c->BaudRate != p->BaudRate) { c->BaudRate = p->BaudRate; c->StateDirty = TRUE; }
        break;
    }
    case VSP_IOCTL_SERIAL_GET_BAUD_RATE: {
        VSP_SERIAL_BAUD_RATE* p = NULL;
        GET_OUT(VSP_SERIAL_BAUD_RATE, p);
        p->BaudRate = c->BaudRate;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_LINE_CONTROL: {
        VSP_SERIAL_LINE_CONTROL* p = NULL;
        GET_IN(VSP_SERIAL_LINE_CONTROL, p);
        if (p->WordLength < 5 || p->WordLength > 8 || p->Parity > VSP_SPACE_PARITY ||
            p->StopBits > VSP_STOP_BITS_2) {
            st = STATUS_INVALID_PARAMETER;
            break;
        }
        if (memcmp(&c->LineControl, p, sizeof(*p)) != 0) { c->LineControl = *p; c->StateDirty = TRUE; }
        break;
    }
    case VSP_IOCTL_SERIAL_GET_LINE_CONTROL: {
        VSP_SERIAL_LINE_CONTROL* p = NULL;
        GET_OUT(VSP_SERIAL_LINE_CONTROL, p);
        *p = c->LineControl;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_CHARS: {
        VSP_SERIAL_CHARS* p = NULL;
        GET_IN(VSP_SERIAL_CHARS, p);
        if (memcmp(&c->Chars, p, sizeof(*p)) != 0) { c->Chars = *p; c->StateDirty = TRUE; }
        break;
    }
    case VSP_IOCTL_SERIAL_GET_CHARS: {
        VSP_SERIAL_CHARS* p = NULL;
        GET_OUT(VSP_SERIAL_CHARS, p);
        *p = c->Chars;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_HANDFLOW: {
        VSP_SERIAL_HANDFLOW* p = NULL;
        GET_IN(VSP_SERIAL_HANDFLOW, p);
        ApplyHandFlow(c, p);
        break;
    }
    case VSP_IOCTL_SERIAL_GET_HANDFLOW: {
        VSP_SERIAL_HANDFLOW* p = NULL;
        GET_OUT(VSP_SERIAL_HANDFLOW, p);
        *p = c->HandFlow;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_TIMEOUTS: {
        VSP_SERIAL_TIMEOUTS* p = NULL;
        GET_IN(VSP_SERIAL_TIMEOUTS, p);
        if (p->ReadIntervalTimeout == MAXULONG && p->ReadTotalTimeoutMultiplier == MAXULONG &&
            p->ReadTotalTimeoutConstant == MAXULONG) {
            st = STATUS_INVALID_PARAMETER;
            break;
        }
        c->Timeouts = *p;
        break;
    }
    case VSP_IOCTL_SERIAL_GET_TIMEOUTS: {
        VSP_SERIAL_TIMEOUTS* p = NULL;
        GET_OUT(VSP_SERIAL_TIMEOUTS, p);
        *p = c->Timeouts;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_QUEUE_SIZE: {
        VSP_SERIAL_QUEUE_SIZE* p = NULL;
        GET_IN(VSP_SERIAL_QUEUE_SIZE, p);
        c->QueueSize = *p;      /* rings are fixed and larger than any sane request */
        break;
    }
    case VSP_IOCTL_SERIAL_SET_DTR:
    case VSP_IOCTL_SERIAL_CLR_DTR:
        if ((c->HandFlow.ControlHandShake & VSP_SERIAL_DTR_MASK) == VSP_SERIAL_DTR_HANDSHAKE) {
            st = STATUS_INVALID_PARAMETER;
            break;
        }
        c->DtrManual = (code == VSP_IOCTL_SERIAL_SET_DTR);
        break;
    case VSP_IOCTL_SERIAL_SET_RTS:
    case VSP_IOCTL_SERIAL_CLR_RTS: {
        ULONG mode = c->HandFlow.FlowReplace & VSP_SERIAL_RTS_MASK;
        if (mode == VSP_SERIAL_RTS_HANDSHAKE || mode == VSP_SERIAL_TRANSMIT_TOGGLE) {
            st = STATUS_INVALID_PARAMETER;
            break;
        }
        c->RtsManual = (code == VSP_IOCTL_SERIAL_SET_RTS);
        break;
    }
    case VSP_IOCTL_SERIAL_GET_DTRRTS: {
        ULONG* p = NULL;
        GET_OUT(ULONG, p);
        *p = (c->Dtr ? VSP_SERIAL_DTR_STATE : 0) | (c->Rts ? VSP_SERIAL_RTS_STATE : 0);
        break;
    }
    case VSP_IOCTL_SERIAL_GET_MODEM_CONTROL: {
        ULONG* p = NULL;
        GET_OUT(ULONG, p);
        *p = (c->Dtr ? VSP_SERIAL_MCR_DTR : 0) | (c->Rts ? VSP_SERIAL_MCR_RTS : 0) | VSP_SERIAL_MCR_OUT2;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_MODEM_CONTROL: {
        ULONG* p = NULL;
        ULONG rtsMode = c->HandFlow.FlowReplace & VSP_SERIAL_RTS_MASK;
        GET_IN(ULONG, p);
        if ((c->HandFlow.ControlHandShake & VSP_SERIAL_DTR_MASK) != VSP_SERIAL_DTR_HANDSHAKE)
            c->DtrManual = (*p & VSP_SERIAL_MCR_DTR) != 0;
        if (rtsMode != VSP_SERIAL_RTS_HANDSHAKE && rtsMode != VSP_SERIAL_TRANSMIT_TOGGLE)
            c->RtsManual = (*p & VSP_SERIAL_MCR_RTS) != 0;
        break;
    }
    case VSP_IOCTL_SERIAL_GET_MODEMSTATUS: {
        ULONG* p = NULL;
        GET_OUT(ULONG, p);
        *p = c->ModemStatus;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_BREAK_ON:
        if (!c->BreakOn) { c->BreakOn = TRUE; c->StateDirty = TRUE; }
        break;
    case VSP_IOCTL_SERIAL_SET_BREAK_OFF:
        if (c->BreakOn) { c->BreakOn = FALSE; c->StateDirty = TRUE; }
        break;
    case VSP_IOCTL_SERIAL_IMMEDIATE_CHAR: {
        UCHAR* p = NULL;
        GET_IN(UCHAR, p);
        if (c->PrioCount >= VSP_PRIO_SIZE) { st = STATUS_DEVICE_BUSY; break; }
        PrioAdd(c, *p);
        break;
    }
    case VSP_IOCTL_SERIAL_SET_XOFF:
        c->TxXoffHold = TRUE;
        break;
    case VSP_IOCTL_SERIAL_SET_XON:
        c->TxXoffHold = FALSE;
        break;
    case VSP_IOCTL_SERIAL_SET_WAIT_MASK: {
        ULONG* p = NULL;
        WDFREQUEST w;
        GET_IN(ULONG, p);
        while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(c->AppWaitQueue, &w))) {
            ULONG* out = NULL;
            if (NT_SUCCESS(WdfRequestRetrieveOutputBuffer(w, sizeof(ULONG), (PVOID*)&out, NULL))) {
                *out = 0;
                WdfRequestCompleteWithInformation(w, STATUS_SUCCESS, sizeof(ULONG));
            } else {
                WdfRequestComplete(w, STATUS_SUCCESS);
            }
        }
        c->WaitMask = *p;
        c->EventHistory = 0;
        break;
    }
    case VSP_IOCTL_SERIAL_GET_WAIT_MASK: {
        ULONG* p = NULL;
        GET_OUT(ULONG, p);
        *p = c->WaitMask;
        break;
    }
    case VSP_IOCTL_SERIAL_WAIT_ON_MASK: {
        ULONG* p = NULL;
        ULONG queued = 0;
        GET_OUT(ULONG, p);
        if (c->WaitMask == 0) { st = STATUS_INVALID_PARAMETER; info = 0; break; }
        WdfIoQueueGetState(c->AppWaitQueue, &queued, NULL);
        if (queued != 0) { st = STATUS_INVALID_PARAMETER; info = 0; break; }
        if (c->EventHistory & c->WaitMask) {
            *p = c->EventHistory & c->WaitMask;
            c->EventHistory = 0;
            break;
        }
        st = WdfRequestForwardToIoQueue(Request, c->AppWaitQueue);
        if (NT_SUCCESS(st)) pending = TRUE;
        info = 0;
        break;
    }
    case VSP_IOCTL_SERIAL_PURGE: {
        ULONG* p = NULL;
        GET_IN(ULONG, p);
        if (*p & ~0x0Fu) { st = STATUS_INVALID_PARAMETER; break; }
        PurgeApp(c, *p);
        break;
    }
    case VSP_IOCTL_SERIAL_GET_COMMSTATUS: {
        VSP_SERIAL_STATUS* p = NULL;
        GET_OUT(VSP_SERIAL_STATUS, p);
        ZeroMemory(p, sizeof(*p));
        p->Errors = c->Errors;
        c->Errors = 0;
        p->HoldReasons = HoldReasons(c);
        p->AmountInInQueue = c->Rx.Count;
        p->AmountInOutQueue = c->Tx.Count + c->PrioCount;
        if (c->WriteCur != NULL) {
            WDF_REQUEST_PARAMETERS wp;
            WDF_REQUEST_PARAMETERS_INIT(&wp);
            WdfRequestGetParameters(c->WriteCur, &wp);
            p->AmountInOutQueue += (ULONG)wp.Parameters.Write.Length - GetRequestContext(c->WriteCur)->Done;
        }
        p->WaitForImmediate = c->PrioCount != 0;
        break;
    }
    case VSP_IOCTL_SERIAL_GET_PROPERTIES: {
        VSP_SERIAL_COMMPROP* p = NULL;
        GET_OUT(VSP_SERIAL_COMMPROP, p);
        ZeroMemory(p, sizeof(*p));
        p->PacketLength = sizeof(*p);
        p->PacketVersion = 2;
        p->ServiceMask = 0x00000001;        /* SERIAL_SP_SERIALCOMM */
        p->MaxTxQueue = 0;
        p->MaxRxQueue = 0;
        p->MaxBaud = 0x10000000;            /* SERIAL_BAUD_USER */
        p->ProvSubType = 0x00000001;        /* SERIAL_SP_RS232 */
        p->ProvCapabilities = 0x01FF;       /* DTRDSR RTSCTS CD PARITY XONXOFF SETXCHAR TOTAL/INT TIMEOUTS SPECIALCHARS */
        p->SettableParams = 0x007F;
        p->SettableBaud = 0x1006FFFF;
        p->SettableData = 0x000F;
        p->SettableStopParity = 0x1F07;
        p->CurrentTxQueue = c->Tx.Size;
        p->CurrentRxQueue = c->Rx.Size;
        break;
    }
    case VSP_IOCTL_SERIAL_GET_STATS: {
        VSP_SERIALPERF_STATS* p = NULL;
        GET_OUT(VSP_SERIALPERF_STATS, p);
        *p = c->Stats;
        break;
    }
    case VSP_IOCTL_SERIAL_CLEAR_STATS:
        ZeroMemory(&c->Stats, sizeof(c->Stats));
        break;
    case VSP_IOCTL_SERIAL_CONFIG_SIZE: {
        ULONG* p = NULL;
        GET_OUT(ULONG, p);
        *p = 0;
        break;
    }
    case VSP_IOCTL_SERIAL_LSRMST_INSERT: {
        UCHAR* p = NULL;
        GET_IN(UCHAR, p);
        c->EscapeChar = *p;
        break;
    }
    case VSP_IOCTL_SERIAL_SET_FIFO_CONTROL:
    case VSP_IOCTL_SERIAL_RESET_DEVICE:
    case VSP_IOCTL_SERIAL_APPLY_DEFAULT_CONFIG:
        break;
    case VSP_IOCTL_SERIAL_XOFF_COUNTER:
    case VSP_IOCTL_SERIAL_GET_COMMCONFIG:
    case VSP_IOCTL_SERIAL_SET_COMMCONFIG:
        st = STATUS_NOT_SUPPORTED;
        break;
    default:
        st = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    if (pending) return;
    if (!NT_SUCCESS(st)) info = 0;
    WdfRequestCompleteWithInformation(Request, st, info);
}

static VOID ControlIoctl(PDEVICE_CONTEXT c, WDFREQUEST Request, ULONG code)
{
    NTSTATUS st = STATUS_SUCCESS;
    ULONG_PTR info = 0;
    BOOLEAN pending = FALSE;

    switch (code) {
    case IOCTL_VSP_GET_STATE: {
        PVSP_PORT_STATE p = NULL;
        GET_OUT(VSP_PORT_STATE, p);
        if (c->StateDirty) {
            /* Publish pending changes first so the counter is current. */
            NotifyStateWaiters(c);
        }
        FillState(c, p);
        break;
    }
    case IOCTL_VSP_WAIT_STATE: {
        ULONG* last = NULL;
        PVSP_PORT_STATE p = NULL;
        GET_IN(ULONG, last);
        st = WdfRequestRetrieveOutputBuffer(Request, sizeof(VSP_PORT_STATE), (PVOID*)&p, NULL);
        if (!NT_SUCCESS(st)) break;
        if (c->StateDirty) NotifyStateWaiters(c);
        if (*last != c->ChangeCounter) {
            FillState(c, p);
            info = sizeof(VSP_PORT_STATE);
            break;
        }
        st = WdfRequestForwardToIoQueue(Request, c->CtlStateQueue);
        if (NT_SUCCESS(st)) pending = TRUE;
        break;
    }
    case IOCTL_VSP_SET_MODEM: {
        PVSP_SET_MODEM p = NULL;
        GET_IN(VSP_SET_MODEM, p);
        SetModemStatus(c, (c->ModemStatus & ~p->Mask) | (p->Value & p->Mask));
        break;
    }
    case IOCTL_VSP_SIGNAL_ERRORS: {
        ULONG* p = NULL;
        ULONG ev = 0;
        GET_IN(ULONG, p);
        if (c->AppFile == NULL) break;
        c->Errors |= *p;
        if (*p & VSP_SERIAL_ERROR_BREAK) ev |= VSP_SERIAL_EV_BREAK;
        if (*p & (VSP_SERIAL_ERROR_FRAMING | VSP_SERIAL_ERROR_OVERRUN | VSP_SERIAL_ERROR_PARITY |
                  VSP_SERIAL_ERROR_QUEUEOVERRUN)) ev |= VSP_SERIAL_EV_ERR;
        if (*p & VSP_SERIAL_ERROR_PARITY) { ev |= VSP_SERIAL_EV_PERR; c->Stats.ParityErrorCount++; }
        if (*p & VSP_SERIAL_ERROR_FRAMING) c->Stats.FrameErrorCount++;
        if (*p & VSP_SERIAL_ERROR_OVERRUN) c->Stats.SerialOverrunErrorCount++;
        if (*p & VSP_SERIAL_ERROR_QUEUEOVERRUN) c->Stats.BufferOverrunErrorCount++;
        RaiseEvents(c, ev);
        break;
    }
    case IOCTL_VSP_GET_INFO: {
        PVSP_PORT_INFO p = NULL;
        GET_OUT(VSP_PORT_INFO, p);
        ZeroMemory(p, sizeof(*p));
        p->ProtocolVersion = VSP_PROTOCOL_VERSION;
        wcsncpy_s(p->PortName, VSP_MAX_PORTNAME, c->PortName, _TRUNCATE);
        break;
    }
    case IOCTL_VSP_PURGE: {
        ULONG* p = NULL;
        GET_IN(ULONG, p);
        if (*p & VSP_PURGE_TX) { RingClear(&c->Tx); c->PrioCount = 0; }
        if (*p & VSP_PURGE_RX) RingClear(&c->Rx);
        break;
    }
    default:
        st = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    if (pending) return;
    if (!NT_SUCCESS(st)) info = 0;
    WdfRequestCompleteWithInformation(Request, st, info);
}

VOID EvtIoDeviceControl(_In_ WDFQUEUE Queue, _In_ WDFREQUEST Request, _In_ size_t OutputBufferLength,
                        _In_ size_t InputBufferLength, _In_ ULONG IoControlCode)
{
    PDEVICE_CONTEXT c = GetDeviceContext(WdfIoQueueGetDevice(Queue));
    PFILE_CONTEXT fc = RequestFile(Request);
    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(InputBufferLength);

    if (fc == NULL || !fc->Accepted) {
        WdfRequestComplete(Request, STATUS_INVALID_DEVICE_REQUEST);
        return;
    }
    Lock(c);
    if (fc->IsControl) ControlIoctl(c, Request, IoControlCode);
    else AppIoctl(c, Request, IoControlCode);
    Pump(c);
    Unlock(c);
}

/* ------------------------------------------------------------------------ */
/* Device setup                                                             */
/* ------------------------------------------------------------------------ */

static NTSTATUS ReadPortName(PDEVICE_CONTEXT c)
{
    WDFKEY key = NULL;
    NTSTATUS st;
    DECLARE_CONST_UNICODE_STRING(vspName, VSP_PORTNAME_VALUE);
    DECLARE_CONST_UNICODE_STRING(portName, L"PortName");
    UNICODE_STRING value;
    USHORT got = 0;

    value.Buffer = c->PortName;
    value.Length = 0;
    value.MaximumLength = (USHORT)(sizeof(c->PortName) - sizeof(WCHAR));
    ZeroMemory(c->PortName, sizeof(c->PortName));

    st = WdfDeviceOpenRegistryKey(c->Device, PLUGPLAY_REGKEY_DEVICE, KEY_READ,
                                  WDF_NO_OBJECT_ATTRIBUTES, &key);
    if (!NT_SUCCESS(st)) return st;

    st = WdfRegistryQueryUnicodeString(key, &vspName, &got, &value);
    if (!NT_SUCCESS(st) || value.Length == 0) {
        value.Length = 0;
        st = WdfRegistryQueryUnicodeString(key, &portName, &got, &value);
    }
    WdfRegistryClose(key);
    if (!NT_SUCCESS(st)) return st;
    if (value.Length == 0) return STATUS_OBJECT_NAME_NOT_FOUND;
    c->PortName[value.Length / sizeof(WCHAR)] = L'\0';
    return STATUS_SUCCESS;
}

static VOID ReadPdoName(PDEVICE_CONTEXT c)
{
    WDFMEMORY mem;
    WDF_OBJECT_ATTRIBUTES attr;
    NTSTATUS st;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);
    attr.ParentObject = c->Device;
    c->PdoName[0] = L'\0';
    st = WdfDeviceAllocAndQueryProperty(c->Device, DevicePropertyPhysicalDeviceObjectName,
                                        NonPagedPoolNx, &attr, &mem);
    if (NT_SUCCESS(st)) {
        size_t size = 0;
        PWCHAR p = (PWCHAR)WdfMemoryGetBuffer(mem, &size);
        wcsncpy_s(c->PdoName, ARRAYSIZE(c->PdoName), p, _TRUNCATE);
        WdfObjectDelete(mem);
    }
}

static VOID WriteSerialComm(PDEVICE_CONTEXT c)
{
    WDFKEY key = NULL;
    UNICODE_STRING valueName, data;
    DECLARE_CONST_UNICODE_STRING(subkey, L"SERIALCOMM");
    NTSTATUS st;

    if (c->PdoName[0] == L'\0') return;
    st = WdfDeviceOpenDevicemapKey(c->Device, &subkey, KEY_SET_VALUE, WDF_NO_OBJECT_ATTRIBUTES, &key);
    if (!NT_SUCCESS(st)) {
        VSP_TRACE("cannot open DEVICEMAP\\SERIALCOMM");
        return;
    }
    valueName.Buffer = c->PdoName;
    valueName.Length = (USHORT)(wcslen(c->PdoName) * sizeof(WCHAR));
    valueName.MaximumLength = valueName.Length;
    data.Buffer = c->PortName;
    data.Length = (USHORT)(wcslen(c->PortName) * sizeof(WCHAR));
    data.MaximumLength = data.Length;
    st = WdfRegistryAssignUnicodeString(key, &valueName, &data);
    if (NT_SUCCESS(st)) c->SerialCommWritten = TRUE;
    WdfRegistryClose(key);
}

static VOID RemoveSerialComm(PDEVICE_CONTEXT c)
{
    WDFKEY key = NULL;
    UNICODE_STRING valueName;
    DECLARE_CONST_UNICODE_STRING(subkey, L"SERIALCOMM");

    if (!c->SerialCommWritten) return;
    if (!NT_SUCCESS(WdfDeviceOpenDevicemapKey(c->Device, &subkey, KEY_SET_VALUE,
                                              WDF_NO_OBJECT_ATTRIBUTES, &key))) return;
    valueName.Buffer = c->PdoName;
    valueName.Length = (USHORT)(wcslen(c->PdoName) * sizeof(WCHAR));
    valueName.MaximumLength = valueName.Length;
    WdfRegistryRemoveValue(key, &valueName);
    WdfRegistryClose(key);
    c->SerialCommWritten = FALSE;
}

VOID EvtDeviceContextCleanup(_In_ WDFOBJECT Object)
{
    PDEVICE_CONTEXT c = GetDeviceContext((WDFDEVICE)Object);
    RemoveSerialComm(c);
    RingRelease(&c->Rx);
    RingRelease(&c->Tx);
    if (c->LockInitialized) {
        DeleteCriticalSection(&c->Lock);
        c->LockInitialized = FALSE;
    }
}

static NTSTATUS CreateManualQueue(WDFDEVICE device, WDFQUEUE* q)
{
    WDF_IO_QUEUE_CONFIG qc;
    WDF_IO_QUEUE_CONFIG_INIT(&qc, WdfIoQueueDispatchManual);
    qc.PowerManaged = WdfFalse;
    return WdfIoQueueCreate(device, &qc, WDF_NO_OBJECT_ATTRIBUTES, q);
}

static NTSTATUS CreateTimer(WDFDEVICE device, PFN_WDF_TIMER fn, WDFTIMER* t)
{
    WDF_TIMER_CONFIG tc;
    WDF_OBJECT_ATTRIBUTES attr;
    WDF_TIMER_CONFIG_INIT(&tc, fn);
    tc.AutomaticSerialization = FALSE;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);
    attr.ParentObject = device;
    return WdfTimerCreate(&tc, &attr, t);
}

NTSTATUS EvtDeviceAdd(_In_ WDFDRIVER Driver, _Inout_ PWDFDEVICE_INIT DeviceInit)
{
    NTSTATUS st;
    WDF_OBJECT_ATTRIBUTES attr;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_OBJECT_ATTRIBUTES fileAttr;
    WDF_OBJECT_ATTRIBUTES reqAttr;
    WDF_IO_QUEUE_CONFIG qc;
    WDFDEVICE device;
    PDEVICE_CONTEXT c;
    UNICODE_STRING link;
    WCHAR linkBuf[64];
    DECLARE_CONST_UNICODE_STRING(controlRef, VSP_CONTROL_REFSTRING);
    UNREFERENCED_PARAMETER(Driver);

    WdfDeviceInitSetIoType(DeviceInit, WdfDeviceIoBuffered);

    WDF_FILEOBJECT_CONFIG_INIT(&fileConfig, EvtDeviceFileCreate, EvtFileClose, EvtFileCleanup);
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&fileAttr, FILE_CONTEXT);
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileConfig, &fileAttr);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&reqAttr, REQUEST_CONTEXT);
    WdfDeviceInitSetRequestAttributes(DeviceInit, &reqAttr);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attr, DEVICE_CONTEXT);
    attr.EvtCleanupCallback = EvtDeviceContextCleanup;
    st = WdfDeviceCreate(&DeviceInit, &attr, &device);
    if (!NT_SUCCESS(st)) return st;

    c = GetDeviceContext(device);
    c->Device = device;
    InitializeCriticalSection(&c->Lock);
    c->LockInitialized = TRUE;
    if (!RingInit(&c->Rx, VSP_RING_SIZE) || !RingInit(&c->Tx, VSP_RING_SIZE)) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    /* Defaults match a freshly initialised 16550 under serial.sys. */
    c->BaudRate = 9600;
    c->LineControl.WordLength = 8;
    c->LineControl.Parity = VSP_NO_PARITY;
    c->LineControl.StopBits = VSP_STOP_BIT_1;
    c->HandFlow.ControlHandShake = VSP_SERIAL_DTR_CONTROL;
    c->HandFlow.FlowReplace = VSP_SERIAL_RTS_CONTROL;
    c->HandFlow.XonLimit = (LONG)(VSP_RING_SIZE / 4);
    c->HandFlow.XoffLimit = (LONG)(VSP_RING_SIZE / 8);
    c->Chars.XonChar = 0x11;
    c->Chars.XoffChar = 0x13;
    c->ChangeCounter = 1;

    st = ReadPortName(c);
    if (!NT_SUCCESS(st)) {
        VSP_TRACE("no port name configured (VspPortName / PortName)");
        return st;
    }

    /* \DosDevices\Global\COMx */
    if (wcscpy_s(linkBuf, ARRAYSIZE(linkBuf), L"\\DosDevices\\Global\\") != 0 ||
        wcscat_s(linkBuf, ARRAYSIZE(linkBuf), c->PortName) != 0) {
        return STATUS_INVALID_PARAMETER;
    }
    link.Buffer = linkBuf;
    link.Length = (USHORT)(wcslen(linkBuf) * sizeof(WCHAR));
    link.MaximumLength = (USHORT)sizeof(linkBuf);
    st = WdfDeviceCreateSymbolicLink(device, &link);
    if (!NT_SUCCESS(st)) {
        VSP_TRACE("WdfDeviceCreateSymbolicLink failed");
        return st;
    }

    st = WdfDeviceCreateDeviceInterface(device, &VSP_GUID_DEVINTERFACE_COMPORT, NULL);
    if (!NT_SUCCESS(st)) return st;
    st = WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_VSP_CONTROL, &controlRef);
    if (!NT_SUCCESS(st)) return st;

    ReadPdoName(c);
    WriteSerialComm(c);

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&qc, WdfIoQueueDispatchParallel);
    qc.PowerManaged = WdfFalse;
    qc.EvtIoRead = EvtIoRead;
    qc.EvtIoWrite = EvtIoWrite;
    qc.EvtIoDeviceControl = EvtIoDeviceControl;
    st = WdfIoQueueCreate(device, &qc, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
    if (!NT_SUCCESS(st)) return st;

    if (!NT_SUCCESS(st = CreateManualQueue(device, &c->AppReadQueue))) return st;
    if (!NT_SUCCESS(st = CreateManualQueue(device, &c->AppWriteQueue))) return st;
    if (!NT_SUCCESS(st = CreateManualQueue(device, &c->AppWaitQueue))) return st;
    if (!NT_SUCCESS(st = CreateManualQueue(device, &c->CtlReadQueue))) return st;
    if (!NT_SUCCESS(st = CreateManualQueue(device, &c->CtlWriteQueue))) return st;
    if (!NT_SUCCESS(st = CreateManualQueue(device, &c->CtlStateQueue))) return st;

    if (!NT_SUCCESS(st = CreateTimer(device, EvtReadTotalTimer, &c->ReadTotalTimer))) return st;
    if (!NT_SUCCESS(st = CreateTimer(device, EvtReadIntervalTimer, &c->ReadIntervalTimer))) return st;
    if (!NT_SUCCESS(st = CreateTimer(device, EvtWriteTimer, &c->WriteTimer))) return st;

    return STATUS_SUCCESS;
}

NTSTATUS DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, EvtDeviceAdd);
    return WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
}
