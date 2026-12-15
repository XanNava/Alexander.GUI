package com.alexander.widget;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;

import java.nio.ByteBuffer;
import java.security.GeneralSecurityException;
import java.security.KeyStore;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * Seals the access keys with an AES key that lives in the Android Keystore (hardware-backed where the phone has it) and never leaves it:
 * what is saved in the app's private storage is only ciphertext, and a backup or another app that read the file could not open it.
 * If the Keystore refuses, nothing is stored - there is no plain-text fallback.
 */
final class SecretBox {
	private static final String ALIAS = "alexander.widget.keys.v1";
	private static final String PROVIDER = "AndroidKeyStore";
	private static final int IV_BYTES = 12;

	private SecretBox() {
	}

	static byte[] seal(byte[] plain) throws GeneralSecurityException {
		Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
		cipher.init(Cipher.ENCRYPT_MODE, key());
		byte[] iv = cipher.getIV();
		byte[] sealed = cipher.doFinal(plain);
		return ByteBuffer.allocate(iv.length + sealed.length).put(iv).put(sealed).array();
	}

	static byte[] open(byte[] boxed) throws GeneralSecurityException {
		if (boxed.length <= IV_BYTES) {
			throw new GeneralSecurityException("too short");
		}

		Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
		cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(128, boxed, 0, IV_BYTES));
		return cipher.doFinal(boxed, IV_BYTES, boxed.length - IV_BYTES);
	}

	private static SecretKey key() throws GeneralSecurityException {
		try {
			KeyStore store = KeyStore.getInstance(PROVIDER);
			store.load(null);

			if (store.getKey(ALIAS, null) instanceof SecretKey) {
				return (SecretKey) store.getKey(ALIAS, null);
			}

			KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, PROVIDER);
			generator.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
				.setBlockModes(KeyProperties.BLOCK_MODE_GCM)
				.setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
				.setKeySize(256)
				.build());
			return generator.generateKey();
		}
		catch (java.io.IOException exception) {
			throw new GeneralSecurityException("keystore unavailable");
		}
	}
}
