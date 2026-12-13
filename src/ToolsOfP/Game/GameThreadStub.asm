; Game-thread call stub, installed in a copy of UGameEngine's vtable in place of Tick.
; Data block at +0x100: +0 pending, +8 object, +0x10 function, +0x18 params, +0x20 ProcessEvent, +0x28 original Tick, +0x30 tick counter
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
    mov rcx, [rel $$+0x108]
    mov rdx, [rel $$+0x110]
    mov r8,  [rel $$+0x118]
    call [rel $$+0x120]
    mov qword [rel $$+0x100], 0
.skip:
    movdqu xmm1, [rsp+0x20]
    add rsp, 0x38
    pop r9
    pop r8
    pop rdx
    pop rcx
    jmp [rel $$+0x128]
