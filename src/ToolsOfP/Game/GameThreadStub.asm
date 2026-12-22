; Game-thread call stub, installed in a copy of UGameEngine's vtable in place of Tick.
; Data block at +0x100: +0 pending, +8 object, +0x10 function, +0x18 params, +0x20 ProcessEvent, +0x28 original Tick,
; +0x30 tick counter, +0x38 original vtable, +0x40 calls started, +0x48 calls finished, +0x50 calls refused,
; +0x60 guards: up to 9 pairs (FUObjectItem*, UObject*), ended by a null item.
; Right before the call, every guard is checked on the game thread: the GUObjectArray item must still hold that object,
; and its flags must have neither PendingKill (bit 29) nor Unreachable (bit 28). A load can delete an object between the
; tool's request and this frame; calling into it then crashes the game.
bits 64
default rel
org 0
    push rcx
    push rdx
    push r8
    push r9
    sub rsp, 0x38
    movdqu [rsp+0x20], xmm1
    inc qword [rel $$+0x130]
    cmp qword [rel $$+0x100], 0
    je .skip
    inc qword [rel $$+0x140]
    lea rdx, [rel $$+0x160]
.guard:
    mov rax, [rdx]
    test rax, rax
    jz .call
    mov rcx, [rax]
    cmp rcx, [rdx+8]
    jne .refuse
    test dword [rax+8], 0x30000000
    jnz .refuse
    add rdx, 16
    jmp .guard
.refuse:
    inc qword [rel $$+0x150]
    jmp .done
.call:
    mov rcx, [rel $$+0x108]
    mov rdx, [rel $$+0x110]
    mov r8,  [rel $$+0x118]
    call [rel $$+0x120]
.done:
    mov qword [rel $$+0x100], 0
    inc qword [rel $$+0x148]
.skip:
    movdqu xmm1, [rsp+0x20]
    add rsp, 0x38
    pop r9
    pop r8
    pop rdx
    pop rcx
    jmp [rel $$+0x128]
