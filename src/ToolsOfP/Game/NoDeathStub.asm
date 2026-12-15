; Damage-write detour for "mov [rdi+0Ch],eax / mov rcx,rdi" in the stat value setter (FLStatData*, new value in eax).
; If rdi is one of the HP entries listed at +0x100 (zero-terminated, 15 max), the new value is floored at 1 (No Death).
; Otherwise, for HP stats (type 1): All: No Damage (+0x198 nonzero) keeps the old value when it would drop,
; All: No Death (+0x18C nonzero) floors it at 1, and One-Shot Kill (+0x188 nonzero) sends any drop of an HP
; entry other than the player's (+0x190) straight to 0.
; +0x1A0: a stat entry that may go up but never down (the player's poise, for Infinite Poise).
; +0x180: return address (the instruction after the patched 6 bytes).
bits 64
default rel
org 0
    lea rcx, [rel $$+0x100]
.loop:
    cmp qword [rcx], 0
    je .notlisted
    cmp [rcx], rdi
    je .floor
    add rcx, 8
    jmp .loop
.floor:
    cmp eax, 1
    jge .write
    mov eax, 1
    jmp .write
.notlisted:
    cmp rdi, [rel $$+0x1A0]     ; Infinite Poise: the player's poise entry never drops
    jne .hp
    cmp eax, [rdi+0x0C]
    jge .write
    mov eax, [rdi+0x0C]
    jmp .write
.hp:
    cmp byte [rdi+0x08], 1
    jne .write
    cmp dword [rel $$+0x198], 0
    je .nodeath
    cmp eax, [rdi+0x0C]
    jge .write
    mov eax, [rdi+0x0C]
    jmp .write
.nodeath:
    cmp dword [rel $$+0x18C], 0
    jne .floor
    cmp dword [rel $$+0x188], 0
    je .write
    cmp rdi, [rel $$+0x190]
    je .write
    cmp eax, [rdi+0x0C]
    jge .write
    xor eax, eax
.write:
    mov [rdi+0x0C], eax
    mov rcx, rdi
    jmp [rel $$+0x180]
