#!/usr/bin/env python3
"""ファーム更新用の署名ツール（標準ライブラリだけ。ed25519 は RFC 8032 の実装）。

  sign_image.py keygen [--out ptt-pad-signing.key]   署名鍵を作る。秘密鍵（16 進 64 文字）をファイルに書き、公開鍵を表示する
  sign_image.py pubkey --key <ファイル>              秘密鍵から公開鍵を表示する
  sign_image.py sign <app.bin> (--key <ファイル> | --key-env <環境変数名>) [--out app.sig]
                                                     app.bin（4 バイトの倍数にそろえた内容）の SHA-512 に署名して、64 バイトの .sig を書く

秘密鍵はリポジトリに入れない（*.key は .gitignore 済み）。公開鍵は firmware/update-pubkey.hex に入れる。
署名の対象は、PC が送るイメージそのもの（末尾を 0xFF で 4 バイトの倍数にそろえたもの）の SHA-512 で、
embassy-boot の ed25519 検証（ファーム側 mgmt.rs の sig_ok）と同じ方式。
"""
import hashlib
import os
import sys

# ---- ed25519 (RFC 8032, 参照実装。署名は 1 回だけなので速さは気にしない) ----
P = 2**255 - 19
L = 2**252 + 27742317777372353535851937790883648493
D = -121665 * pow(121666, P - 2, P) % P
I = pow(2, (P - 1) // 4, P)


def _inv(x):
    return pow(x, P - 2, P)


def _xrecover(y):
    xx = (y * y - 1) * _inv(D * y * y + 1)
    x = pow(xx, (P + 3) // 8, P)
    if (x * x - xx) % P != 0:
        x = x * I % P
    if x % 2 != 0:
        x = P - x
    return x


BY = 4 * _inv(5) % P
B = (_xrecover(BY), BY)


def _add(p, q):
    x1, y1 = p
    x2, y2 = q
    t = D * x1 * x2 * y1 * y2
    return ((x1 * y2 + x2 * y1) * _inv(1 + t) % P, (y1 * y2 + x1 * x2) * _inv(1 - t) % P)


def _mul(p, e):
    q = (0, 1)
    while e:
        if e & 1:
            q = _add(q, p)
        p = _add(p, p)
        e >>= 1
    return q


def _enc(p):
    x, y = p
    return (y | ((x & 1) << 255)).to_bytes(32, "little")


def _h(m):
    return hashlib.sha512(m).digest()


def _clamp(seed):
    a = int.from_bytes(_h(seed)[:32], "little")
    a &= (1 << 254) - 8
    a |= 1 << 254
    return a


def public_key(seed):
    return _enc(_mul(B, _clamp(seed)))


def sign(seed, msg):
    h = _h(seed)
    a = _clamp(seed)
    pub = _enc(_mul(B, a))
    r = int.from_bytes(_h(h[32:] + msg), "little") % L
    big_r = _enc(_mul(B, r))
    k = int.from_bytes(_h(big_r + pub + msg), "little") % L
    s = (r + k * a) % L
    return big_r + s.to_bytes(32, "little")


# ---- コマンド ----
def read_seed(path=None, env=None):
    text = os.environ.get(env, "") if env else open(path, encoding="ascii").read()
    text = "".join(text.split())
    if len(text) != 64:
        sys.exit("秘密鍵は 16 進 64 文字です")
    return bytes.fromhex(text)


def padded_image(path):
    data = open(path, "rb").read()
    return data + b"\xff" * (-len(data) % 4)


def main(argv):
    if len(argv) >= 2 and argv[1] == "keygen":
        out = argv[argv.index("--out") + 1] if "--out" in argv else "ptt-pad-signing.key"
        if os.path.exists(out):
            sys.exit(f"{out} がすでにあります。上書きしません")
        seed = os.urandom(32)
        fd = os.open(out, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w", encoding="ascii") as f:
            f.write(seed.hex() + "\n")
        print(f"秘密鍵を {out} に書きました。リポジトリや共有の場所に置かず、なくさないでください。")
        print("GitHub Actions で署名するときは、この中身を、リポジトリの Secrets（PTT_PAD_SIGNING_KEY）に入れます。")
        print("公開鍵（firmware/update-pubkey.hex に入れる。公開してよい）:")
        print(public_key(seed).hex())
    elif len(argv) >= 4 and argv[1] == "pubkey" and argv[2] == "--key":
        print(public_key(read_seed(path=argv[3])).hex())
    elif len(argv) >= 5 and argv[1] == "sign":
        image = argv[2]
        if argv[3] == "--key":
            seed = read_seed(path=argv[4])
        elif argv[3] == "--key-env":
            seed = read_seed(env=argv[4])
        else:
            sys.exit(__doc__)
        out = argv[argv.index("--out") + 1] if "--out" in argv else os.path.splitext(image)[0] + ".sig"
        digest = hashlib.sha512(padded_image(image)).digest()
        sig = sign(seed, digest)
        open(out, "wb").write(sig)
        print(f"{out}: 署名（64 バイト）。公開鍵 {public_key(seed).hex()}")
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main(sys.argv)
