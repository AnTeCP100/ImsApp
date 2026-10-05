#!/usr/bin/env python3
r"""
IMS-AKA 離線探測工具

從 401 挑戰的 nonce 反推伺服器實際使用的 K / OP / 演算法，
不需要連線、不需要伺服器權限，只要一份 RegTestLog.txt。

    nonce = base64( RAND(16) || AUTN(16) )
    AUTN  = (SQN xor AK)(6) || AMF(2) || MAC-A(8)

對每個候選 K 算出 MAC-A 與 AUTN 內的比對，命中即為正解。

用法
    python aka_probe.py                       # 自動尋找 RegTestLog.txt
    python aka_probe.py --nonce "<base64>"
    python aka_probe.py --log <路徑>
    python aka_probe.py --gui-key 000102...   # 在 IMS GUI 金鑰欄位實際打的字
    python aka_probe.py --key 0xAABB... --key mysecret
    python aka_probe.py --op 0x00112233445566778899aabbccddeeff

需要： pip install pycryptodome

演算法實作已通過 3GPP TS 35.207 Test Set 1 驗證（--selftest 可重跑）。
"""
import argparse
import base64
import os
import re
import sys

try:
    from Crypto.Cipher import AES
except ImportError:
    sys.exit("需要 pycryptodome：  pip install pycryptodome")


# ── Milenage (3GPP TS 35.206) ──────────────────────────────────
def _rot(x, n):
    b = n // 8
    return x[b:] + x[:b]


def _xor(a, b):
    return bytes(i ^ j for i, j in zip(a, b))


def _aes(k, d):
    return AES.new(k, AES.MODE_ECB).encrypt(d)


def opc_of(K, OP):
    return _xor(_aes(K, OP), OP)


def milenage(K, OP, RAND, SQN, AMF):
    """回傳 (MAC_A, RES, CK, IK, AK)"""
    OPc = opc_of(K, OP)
    TEMP = _aes(K, _xor(RAND, OPc))

    IN1 = SQN + AMF + SQN + AMF
    OUT1 = _xor(_aes(K, _xor(TEMP, _rot(_xor(IN1, OPc), 64))), OPc)

    def out(c, r):                     # OUT_i = E_K( rot(TEMP^OPc, r_i) ^ c_i ) ^ OPc
        t = bytearray(_rot(_xor(TEMP, OPc), r))
        t[15] ^= c
        return _xor(_aes(K, bytes(t)), OPc)

    OUT2, OUT3, OUT4 = out(1, 0), out(2, 32), out(4, 64)
    return OUT1[:8], OUT2[8:16], OUT3, OUT4, OUT2[:6]


# ── 3GPP TS 34.108 §8.1.2 XOR 測試演算法 ───────────────────────
def test_algo(K, RAND, SQN, AMF):
    """回傳 (MAC_A, RES, AK)。不使用 OP。"""
    XDOUT = _xor(K, RAND)
    return _xor(XDOUT[:8], SQN + AMF), XDOUT, XDOUT[3:9]


def selftest():
    h = bytes.fromhex
    K = h("465b5ce8b199b49faa5f0a2ee238a6bc")
    RAND = h("23553cbe9637a89d218ae64dae47bf35")
    SQN, AMF = h("ff9bb4d0b607"), h("b9b9")
    OP = h("cdc202d5123e20f62b6d676ac72cb318")
    exp = dict(OPc="cd63cb71954a9f4e48a5994e37a02baf", MACA="4a9ffac354dfafb3",
               RES="a54211d5e3ba50bf", CK="b40ba9a3c58b2a05bbf0d987b21bf8cb",
               IK="f769bcd751044604127672711c6d3441", AK="aa689c648370")
    maca, res, ck, ik, ak = milenage(K, OP, RAND, SQN, AMF)
    got = dict(OPc=opc_of(K, OP).hex(), MACA=maca.hex(), RES=res.hex(),
               CK=ck.hex(), IK=ik.hex(), AK=ak.hex())
    ok = True
    for k in exp:
        good = got[k] == exp[k]
        ok &= good
        print(f"  {'OK ' if good else 'BAD'} {k:<5} {got[k]}")
    print("\nTS 35.207 Test Set 1：" + ("全數符合" if ok else "有誤"))
    return 0 if ok else 1


def pad16(b):
    return (b + bytes(16))[:16]


def parse_key(s):
    """'0x...' 32 位 hex → 16 bytes；其餘視為 ASCII 並補 0 至 16 bytes"""
    t = s[2:] if s[:2].lower() == "0x" else s
    if len(t) == 32:
        try:
            return bytes.fromhex(t)
        except ValueError:
            pass
    return pad16(s.encode())


def server_k(stored):
    """重現伺服器 FHoSS MAR.obtainAkaKey() 的解讀方式。

    stored 是 impi.k 欄位裡實際存放的字串。
        長度 34 且以 "0x" 開頭 -> 後 32 字元 hex 解碼成 16 bytes
        其餘                   -> 直接取原始位元組，補 0 至 16
    """
    b = stored.encode()
    if len(b) == 34 and b[:2].lower() == b"0x":
        try:
            return bytes.fromhex(stored[2:])
        except ValueError:
            pass
    return pad16(b)


def gui_k(typed):
    """重現 GUI 的行為：欄位輸入會被加上 "0x" 前綴再送給伺服器。

        _cmdMsg.addUser.key = "0x" + key;
    """
    return server_k("0x" + typed)


def main():
    ap = argparse.ArgumentParser(description="IMS-AKA 離線探測")
    ap.add_argument("--nonce", help="401 挑戰裡的 base64 nonce")
    ap.add_argument("--log", help="RegTestLog.txt，自動抓最後一個 nonce")
    ap.add_argument("--op", default="0x" + "00" * 16, help="OP，預設全 0")
    ap.add_argument("--key", action="append", default=[], help="額外候選 K（直接指定 16 bytes），可重複")
    ap.add_argument("--gui-key", action="append", default=[],
                    help="在 IMS GUI 金鑰欄位「實際打的字」，工具會自動補上 GUI 加的 0x 前綴，可重複")
    ap.add_argument("--selftest", action="store_true", help="只跑演算法自我驗證")
    a = ap.parse_args()

    if a.selftest:
        return selftest()

    nonce = a.nonce
    if not nonce:
        here = os.path.dirname(os.path.abspath(__file__))
        cands = [a.log] if a.log else [
            os.path.join(here, "..", "RegTestLog.txt"),
            os.path.join(here, "..", "ImsApp.RegTest", "RegTestLog.txt"),
            os.path.join(here, "RegTestLog.txt"),
            "RegTestLog.txt",
        ]
        path = next((p for p in cands if p and os.path.isfile(p)), None)
        if not path:
            print("找不到日誌檔，已嘗試：")
            for p in cands:
                if p:
                    print("   ", os.path.normpath(os.path.abspath(p)))
            sys.exit("\n請用 --log <路徑> 指定，或用 --nonce 直接貼上 nonce")

        txt = open(path, encoding="utf-8", errors="replace").read()
        m = re.findall(r'nonce="([A-Za-z0-9+/=]{20,})"', txt)
        if not m:
            sys.exit(f"{os.path.normpath(path)} 裡找不到 nonce\n"
                     "（伺服器沒送 401 挑戰 —— 該帳號的 AUTH 有開嗎？）")
        nonce = m[-1]
        print(f"日誌   {os.path.normpath(path)}")
        print(f"nonce  {nonce}  （共 {len(m)} 個，取最後一個）\n")

    raw = base64.b64decode(nonce)
    if len(raw) != 32:
        sys.exit(f"nonce 解碼後應為 32 bytes，實得 {len(raw)}")

    RAND, AUTN = raw[:16], raw[16:]
    SQN_AK, AMF, MAC_A = AUTN[:6], AUTN[6:8], AUTN[8:16]
    OP = parse_key(a.op)

    print(f"RAND     {RAND.hex()}")
    print(f"AUTN     {AUTN.hex()}")
    print(f"  SQN^AK {SQN_AK.hex()}")
    print(f"  AMF    {AMF.hex()}      <- 伺服器實際送出的 AMF")
    print(f"  MAC-A  {MAC_A.hex()}")
    print(f"OP       {OP.hex()}\n")

    cands = [
        ("hex 0x000102...0f (add_ims_user.sh 預設)", bytes(range(16))),
        ("ASCII '0x00010203040506' (未套 patch 的行為)", pad16(b"0x000102030405060708090a0b0c0d0e0f")),
        ("ASCII '100'", pad16(b"100")),
        ("ASCII '0910000001'", pad16(b"0910000001")),
        ("ASCII IMPI 前 16 字元", pad16(b"100@ims.mnc001.mcc001.3gppnetwork.org")),
        ("全 0", bytes(16)),
    ] + [(f"自訂 {k}", parse_key(k)) for k in a.key] \
      + [(f"GUI 輸入 '{k}'  (存成 0x{k})", gui_k(k)) for k in a.gui_key]

    # 每個候選 K 掃 4 種組合：
    #   演算法      Milenage / Test(XOR)
    #   AK 遮罩     有 (HSSProperties.USE_AK=true) / 無
    print(f"{'候選 K':<44} {'演算法':<11} {'AK遮罩':<7} 結果")
    print("-" * 78)
    hits = []
    for name, K in cands:
        *_, ak = milenage(K, OP, RAND, bytes(6), AMF)
        _, _, akt = test_algo(K, RAND, bytes(6), AMF)

        trials = [
            ("Milenage",  "有", _xor(SQN_AK, ak),  lambda s: milenage(K, OP, RAND, s, AMF)[:2]),
            ("Milenage",  "無", SQN_AK,            lambda s: milenage(K, OP, RAND, s, AMF)[:2]),
            ("Test(XOR)", "有", _xor(SQN_AK, akt), lambda s: test_algo(K, RAND, s, AMF)[:2]),
            ("Test(XOR)", "無", SQN_AK,            lambda s: test_algo(K, RAND, s, AMF)[:2]),
        ]
        first = True
        for algo, akmask, sqn, fn in trials:
            mac, res = fn(sqn)
            good = mac == MAC_A
            if good:
                hits.append((name, K, f"{algo} (AK遮罩={akmask})", res, sqn))
            print(f"{(name if first else ''):<44} {algo:<11} {akmask:<7} {'*** 命中' if good else '-'}")
            first = False

    print()
    if hits:
        for name, K, algo, res, sqn in hits:
            print(f"*** 命中：{name}")
            print(f"    K      = 0x{K.hex()}")
            print(f"    演算法  = {algo}")
            print(f"    SQN    = {sqn.hex()}")
            print(f"    RES    = {res.hex()}")
            print(f"\n    → dotnet run -- --password 0x{K.hex()}")
    else:
        print("全部候選皆未命中。可能原因：")
        print("  1. 該帳號的 K 不是預設值（GUI 新增時帶了自訂金鑰）")
        print("     -> 用 --gui-key 填上你在 GUI 欄位實際打的字，例如")
        print("        python aka_probe.py --log ... --gui-key 1234")
        print("  2. 該帳號的 OP 不是全 0（用 --op 指定）")
        print("  3. 用 --key 直接指定完整的 16 bytes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
