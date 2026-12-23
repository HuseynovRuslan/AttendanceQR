/* Read a password on stdin. Decode exactly one password-protected identity in
 * memory. No PEM output, compatibility re-export, key file, or login keychain.
 * On non-Apple systems the only supported operation is a local format test. */
#include <stdio.h>
#include <string.h>
#include <stdint.h>
#include <stdbool.h>
#include <sys/resource.h>
#include <openssl/crypto.h>
#include <openssl/err.h>
#include <openssl/evp.h>
#include <openssl/pkcs12.h>
#include <openssl/x509.h>
#ifdef __APPLE__
#include <Security/Security.h>
#include <CoreFoundation/CoreFoundation.h>
#endif

static int one_pair(PKCS12 *p12, const char *pw) {
    int keys = 0, certs = 0, ok = 1;
    STACK_OF(PKCS7) *safes = PKCS12_unpack_authsafes(p12);
    if (!safes) return 0;
    for (int i = 0; ok && i < sk_PKCS7_num(safes); i++) {
        PKCS7 *safe = sk_PKCS7_value(safes, i);
        STACK_OF(PKCS12_SAFEBAG) *bags = PKCS7_type_is_data(safe)
            ? PKCS12_unpack_p7data(safe)
            : PKCS7_type_is_encrypted(safe) ? PKCS12_unpack_p7encdata(safe, pw, -1) : NULL;
        if (!bags) { ok = 0; break; }
        for (int j = 0; j < sk_PKCS12_SAFEBAG_num(bags); j++) {
            int kind = PKCS12_SAFEBAG_get_nid(sk_PKCS12_SAFEBAG_value(bags, j));
            if (kind == NID_pkcs8ShroudedKeyBag) keys++;
            else if (kind == NID_certBag) certs++;
            else ok = 0;
        }
        sk_PKCS12_SAFEBAG_pop_free(bags, PKCS12_SAFEBAG_free);
    }
    sk_PKCS7_pop_free(safes, PKCS7_free);
    return ok && keys == 1 && certs == 1;
}

#ifdef __APPLE__
static int install(const char *path, const unsigned char *key, int nk,
                   const unsigned char *der, int nd) {
    SecKeychainRef kc = NULL;
    SecAccessRef access = NULL;
    SecTrustedApplicationRef apps[2] = {NULL, NULL};
    CFArrayRef allow = NULL, items = NULL;
    CFDataRef secret = NULL, cert = NULL;
    int ok = 0;
    SecItemImportExportKeyParameters params = {0};
    SecExternalFormat fmt = kSecFormatOpenSSL;
    SecExternalItemType kind = kSecItemTypePrivateKey;
    if (SecKeychainSetUserInteractionAllowed(false) ||
        SecKeychainOpen(path, &kc) || !kc ||
        SecTrustedApplicationCreateFromPath("/usr/bin/codesign", &apps[0]) ||
        SecTrustedApplicationCreateFromPath("/usr/bin/security", &apps[1])) goto done;
    allow = CFArrayCreate(NULL, (const void **)apps, 2, &kCFTypeArrayCallBacks);
    if (!allow || SecAccessCreate(CFSTR("QRLog Test temporary distribution key"), allow, &access)
        || !access) goto done;
    params.version = SEC_KEY_IMPORT_EXPORT_PARAMS_VERSION;
    params.flags = kSecKeyImportOnlyOne;
    params.accessRef = access;
    secret = CFDataCreateWithBytesNoCopy(NULL, key, nk, kCFAllocatorNull);
    cert = CFDataCreateWithBytesNoCopy(NULL, der, nd, kCFAllocatorNull);
    if (!secret || !cert || SecItemImport(secret, NULL, &fmt, &kind, 0, &params, kc, &items)
        || !items || CFArrayGetCount(items) != 1 || kind != kSecItemTypePrivateKey) goto done;
    CFRelease(items);
    items = NULL;
    fmt = kSecFormatX509Cert;
    kind = kSecItemTypeCertificate;
    if (SecItemImport(cert, NULL, &fmt, &kind, 0, NULL, kc, &items)
        || !items || CFArrayGetCount(items) != 1 || kind != kSecItemTypeCertificate) goto done;
    ok = 1;
done:
    if (items) CFRelease(items);
    if (secret) CFRelease(secret);
    if (cert) CFRelease(cert);
    if (access) CFRelease(access);
    if (allow) CFRelease(allow);
    if (apps[0]) CFRelease(apps[0]);
    if (apps[1]) CFRelease(apps[1]);
    if (kc) CFRelease(kc);
    return ok;
}
#endif

int main(int argc, char **argv) {
    struct rlimit lim = {0,0};
    if (setrlimit(RLIMIT_CORE, &lim) != 0 || argc != 3) return 2;
    /* The loaded libcrypto must be the one whose headers were compiled in. */
    if (OpenSSL_version_num() != OPENSSL_VERSION_NUMBER) return 2;
    int rc = 3, nk = 0;
    char pw[4096] = {0};
    PKCS12 *box = NULL;
    EVP_PKEY *pair = NULL;
    X509 *leaf = NULL;
    unsigned char *key = NULL, *cert = NULL;
    FILE *f = NULL;
    size_t n = fread(pw, 1, sizeof(pw), stdin);
    if (!n || n == sizeof(pw) || ferror(stdin) || strlen(pw) != n) goto done;
    f = fopen(argv[1], "rb");
    if (!f || !(box = d2i_PKCS12_fp(f, NULL)) || fgetc(f) != EOF || ferror(f)) goto done;
    rc = 4;
    if (!PKCS12_mac_present(box) || !PKCS12_verify_mac(box, pw, -1)) goto done;
    rc = 5;
    if (!one_pair(box, pw) || !PKCS12_parse(box, pw, &pair, &leaf, NULL) || !leaf || !pair
        || !X509_check_private_key(leaf, pair) || !EVP_PKEY_is_a(pair, "RSA")
        || EVP_PKEY_get_bits(pair) < 2048) goto done;
    OPENSSL_cleanse(pw, sizeof(pw));
    int nd = i2d_X509(leaf, &cert);
    nk = i2d_PrivateKey(pair, &key);
    if (nk <= 0 || nd <= 0) goto done;
#ifdef __APPLE__
    rc = 6;
    if (!install(argv[2], key, nk, cert, nd)) goto done;
#else
    if (strcmp(argv[2], "--check-only") != 0) goto done;
#endif
    rc = fwrite(cert, 1, (size_t)nd, stdout) == (size_t)nd ? 0 : 7;
done:
    OPENSSL_cleanse(pw, sizeof(pw));
    if (f) fclose(f);
    if (key) OPENSSL_clear_free(key, nk > 0 ? (size_t)nk : 0);
    OPENSSL_free(cert);
    EVP_PKEY_free(pair);
    X509_free(leaf);
    PKCS12_free(box);
    ERR_clear_error();
    return rc;
}
