; Infinite Items: detour on the first 6 bytes ("push rbx / sub rsp,20h") of the item count setter
; (rcx = item, edx = new count, count at [rcx+40h]). A lower count is replaced by the current one, so items are
; never used up but can still be picked up. Return address right after the stub.
bits 64
default rel
org 0
    cmp edx, [rcx+0x40]
    jge .go
    mov edx, [rcx+0x40]
.go:
    push rbx
    sub rsp, 0x20
    jmp [rel ret]
ret: dq 0
