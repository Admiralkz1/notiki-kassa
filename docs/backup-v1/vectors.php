<?php

// Synthetic interoperability fixture only. Never use these keys outside tests.
$path = ($argv[1] ?? '') === '--generate' ? $argv[2] : ($argv[1] ?? __DIR__.'/vector.txt');
if (($argv[1] ?? '') === '--generate') {
    $pair = sodium_crypto_box_keypair();
    $sign = sodium_crypto_sign_keypair();
    $key = random_bytes(32);
    $sealed = sodium_crypto_box_seal($key, sodium_crypto_box_publickey($pair));
    [$state, $header] = sodium_crypto_secretstream_xchacha20poly1305_init_push($key);
    $aad = 'NB01'.$sealed.$header;
    $plain = 'Notiki / проверка';
    $first = sodium_crypto_secretstream_xchacha20poly1305_push($state, $plain, $aad, 0);
    $last = sodium_crypto_secretstream_xchacha20poly1305_push($state, '', $aad, 3);
    $message = $aad.pack('N', strlen($first)).$first.pack('N', strlen($last)).$last;
    $signature = sodium_crypto_sign_detached($message, sodium_crypto_sign_secretkey($sign));
    $fields = [sodium_crypto_box_publickey($pair), sodium_crypto_box_secretkey($pair),
        sodium_crypto_sign_publickey($sign), $message, $signature, $plain];
    file_put_contents($path, implode("\n", array_map('bin2hex', $fields))."\n");
}
[$pk, $sk, $verify, $message, $signature, $expected] = array_map('hex2bin', file($path, FILE_IGNORE_NEW_LINES));
function checkVector(bool $ok): void
{
    if (! $ok) {
        throw new RuntimeException('Backup v1 fixture mismatch');
    }
}
checkVector($expected === 'Notiki / проверка');
checkVector(sodium_crypto_sign_verify_detached($signature, $message, $verify));
checkVector(! sodium_crypto_sign_verify_detached($signature, substr($message, 0, -1), $verify));
$aad = substr($message, 0, 108);
checkVector(substr($aad, 0, 4) === 'NB01');
$sealed = substr($aad, 4, 80);
checkVector(sodium_crypto_box_seal_open($sealed, sodium_crypto_box_keypair()) === false);
$key = sodium_crypto_box_seal_open($sealed, sodium_crypto_box_keypair_from_secretkey_and_publickey($sk, $pk));
$state = sodium_crypto_secretstream_xchacha20poly1305_init_pull(substr($aad, 84), $key);
$offset = 108;
foreach ([[$expected, 0], ['', 3]] as $frame) {
    $length = unpack('N', substr($message, $offset, 4))[1];
    $offset += 4;
    $chunk = substr($message, $offset, $length);
    $offset += $length;
    $bad = $state;
    checkVector(sodium_crypto_secretstream_xchacha20poly1305_pull($bad, $chunk, $aad.'!') === false);
    checkVector(sodium_crypto_secretstream_xchacha20poly1305_pull($state, $chunk, $aad) === $frame);
}
checkVector($offset === strlen($message));
echo "OK NB01\n";
