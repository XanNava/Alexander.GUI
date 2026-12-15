'use strict';

// The candy generator: the ONE piece of code that draws a candy. Two things use it, so a candy looks the same everywhere:
//   * the Candy theme of the friend page (theme.js) draws one for each project / worker it shows;
//   * icon.html?seed=<name>&size=<px> draws exactly one (Alexander renders that page with headless Chrome to a PNG and uses it as an icon).
// A candy is decided by its seed (a name) and nothing else: no Math.random, no date, no network, no external URL. The same name gives the
// same colours, shape and pattern on every device and every visit. It is plain DOM + CSS set through the style object (that is allowed by the
// relay's strict content security policy, which forbids inline <style> and style="" attributes), and it touches nothing outside its own element.
(function (root) {
	const SHAPES = ['ball', 'square', 'bean', 'wrapped', 'diamond', 'hex'];
	const PATTERNS = ['solid', 'stripes', 'dots', 'swirl', 'rings', 'checker'];

	// 32-bit FNV-1a over the name (lower-cased, so "Alpha" and "alpha" are one candy), then a small seeded generator (mulberry32).
	function hash(text) {
		let h = 2166136261 >>> 0;

		for (let i = 0; i < text.length; i++) {
			h ^= text.charCodeAt(i);
			h = Math.imul(h, 16777619) >>> 0;
		}

		return h >>> 0;
	}

	function generator(seed) {
		let a = seed >>> 0;

		return function () {
			a = (a + 0x6D2B79F5) >>> 0;
			let t = a;
			t = Math.imul(t ^ (t >>> 15), t | 1);
			t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
			return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
		};
	}

	function pick(next, list) {
		return list[Math.floor(next() * list.length) % list.length];
	}

	function between(next, low, high) {
		return Math.round(low + next() * (high - low));
	}

	// Everything about a candy, as plain numbers and words (no DOM): the same name always returns the same object.
	function spec(name) {
		const text = String(name == null ? '' : name).normalize('NFC').trim().toLowerCase();
		const next = generator(hash(text) ^ 0x9E3779B9);
		const hue = between(next, 0, 359);

		return {
			name: text,
			hue,
			hue2: (hue + pick(next, [28, 55, 150, 180, 200, 320])) % 360,
			sat: between(next, 70, 92),
			light: between(next, 48, 60),
			shape: pick(next, SHAPES),
			pattern: pick(next, PATTERNS),
			tilt: between(next, -38, 38),
			density: between(next, 0, 2),
			twoTone: next() < 0.55
		};
	}

	function hsl(h, s, l, a) {
		return 'hsl(' + ((h % 360) + 360) % 360 + ' ' + Math.round(s) + '% ' + Math.round(l) + '%' + (a === undefined ? '' : ' / ' + a) + ')';
	}

	function box(element, left, top, width, height) {
		const style = element.style;
		style.position = 'absolute';
		style.left = left + 'px';
		style.top = top + 'px';
		style.width = width + 'px';
		style.height = height + 'px';
		style.boxSizing = 'border-box';
		return element;
	}

	// The layers of a candy's body, top to bottom: the pattern (if any), then the base gradient. [image, size] pairs.
	function layers(s, px) {
		const accent = s.twoTone ? hsl(s.hue2, s.sat, Math.min(s.light + 14, 72), 0.92) : 'rgba(255, 255, 255, 0.62)';
		const step = px * [0.13, 0.095, 0.075][s.density];
		const list = [];

		switch (s.pattern) {
			case 'stripes':
				list.push(['repeating-linear-gradient(' + (s.tilt + 45) + 'deg, ' + accent + ' 0 ' + step + 'px, transparent ' + step + 'px ' + step * 2 + 'px)', 'auto']);
				break;

			case 'dots':
				list.push(['radial-gradient(circle at 50% 50%, ' + accent + ' 0 ' + (24 + s.density * 4) + '%, transparent ' + (27 + s.density * 4) + '%)', step * 1.9 + 'px ' + step * 1.9 + 'px']);
				break;

			case 'swirl':
				list.push(['repeating-conic-gradient(from ' + s.tilt + 'deg at 50% 50%, ' + accent + ' 0deg ' + (14 + s.density * 4) + 'deg, transparent ' + (14 + s.density * 4) + 'deg ' + (40 - s.density * 6) + 'deg)', 'auto']);
				break;

			case 'rings':
				list.push(['repeating-radial-gradient(circle at 50% 50%, ' + accent + ' 0 ' + step * 0.7 + 'px, transparent ' + step * 0.7 + 'px ' + step * 1.5 + 'px)', 'auto']);
				break;

			case 'checker':
				list.push(['conic-gradient(' + accent + ' 25%, transparent 0 50%, ' + accent + ' 0 75%, transparent 0)', step * 2 + 'px ' + step * 2 + 'px']);
				break;

			default:
				break;
		}

		// The base: a nice gradient, lit from the top left.
		list.push(['radial-gradient(circle at 32% 26%, ' + hsl(s.hue, s.sat - 8, s.light + 22) + ' 0%, ' + hsl(s.hue, s.sat, s.light) + ' 48%, ' + hsl(s.hue + 8, s.sat + 4, s.light - 20) + ' 100%)', 'auto']);
		return list;
	}

	function paint(element, list) {
		element.style.backgroundImage = list.map(item => item[0]).join(', ');
		element.style.backgroundSize = list.map(item => item[1]).join(', ');
		element.style.backgroundRepeat = 'repeat';
		element.style.backgroundPosition = 'center';
	}

	// A soft highlight and a small spark on top of a body (a child of it, so it follows its shape).
	function gloss(body, px) {
		const soft = document.createElement('div');
		box(soft, px * 0.16, px * 0.1, px * 0.46, px * 0.28);
		soft.style.borderRadius = '50%';
		soft.style.transform = 'rotate(-20deg)';
		soft.style.backgroundImage = 'radial-gradient(ellipse at 45% 40%, rgba(255, 255, 255, 0.9), rgba(255, 255, 255, 0) 72%)';
		soft.style.pointerEvents = 'none';

		const spark = document.createElement('div');
		box(spark, px * 0.2, px * 0.2, px * 0.1, px * 0.1);
		spark.style.borderRadius = '50%';
		spark.style.backgroundImage = 'radial-gradient(circle, rgba(255, 255, 255, 0.95), rgba(255, 255, 255, 0) 70%)';
		spark.style.pointerEvents = 'none';

		body.append(soft, spark);
	}

	function shade(body, px, inset) {
		body.style.boxShadow = inset
			? 'inset ' + -px * 0.04 + 'px ' + -px * 0.06 + 'px ' + px * 0.1 + 'px rgba(0, 0, 0, 0.3), inset ' + px * 0.02 + 'px ' + px * 0.03 + 'px ' + px * 0.05 + 'px rgba(255, 255, 255, 0.4)'
			: 'none';
	}

	// One candy as an element of size x size pixels (transparent around it). `name` is the seed.
	function make(name, size) {
		const px = Math.max(16, Math.min(1024, Number(size) || 128));
		const s = spec(name);
		const holder = document.createElement('div');
		holder.setAttribute('aria-hidden', 'true');
		holder.dataset.candy = s.shape + '-' + s.pattern;
		holder.style.cssText = 'position:relative;display:inline-block;flex:none;';
		holder.style.width = px + 'px';
		holder.style.height = px + 'px';

		// The shadow on the table: a flat dark ellipse (cheap: no blur filter, so a grid of them is light on a phone).
		const ground = document.createElement('div');
		box(ground, px * 0.2, px * 0.82, px * 0.6, px * 0.1);
		ground.style.borderRadius = '50%';
		ground.style.backgroundImage = 'radial-gradient(ellipse, rgba(0, 0, 0, 0.3), rgba(0, 0, 0, 0) 70%)';
		holder.append(ground);

		const body = document.createElement('div');
		paint(body, layers(s, px));

		switch (s.shape) {
			case 'square':
				box(body, px * 0.14, px * 0.12, px * 0.72, px * 0.72);
				body.style.borderRadius = '26%';
				shade(body, px, true);
				break;

			case 'bean':
				box(body, px * 0.08, px * 0.26, px * 0.84, px * 0.5);
				body.style.borderRadius = '50%';
				body.style.transform = 'rotate(' + Math.round(s.tilt * 0.8) + 'deg)';
				shade(body, px, true);
				break;

			case 'diamond':
				box(body, px * 0.2, px * 0.16, px * 0.6, px * 0.6);
				body.style.borderRadius = '22%';
				body.style.transform = 'rotate(45deg)';
				shade(body, px, true);
				break;

			case 'hex':
				box(body, px * 0.1, px * 0.1, px * 0.8, px * 0.74);
				body.style.clipPath = 'polygon(25% 3%, 75% 3%, 100% 50%, 75% 97%, 25% 97%, 0% 50%)';
				break;

			case 'wrapped': {
				// A round sweet with a twisted paper at each end: two triangles, then the body over them.
				const paper = [['0% 0%, 100% 34%, 100% 66%, 0% 100%', px * 0.04], ['0% 34%, 100% 0%, 100% 100%, 0% 66%', px * 0.74]];

				for (const [polygon, left] of paper) {
					const wing = document.createElement('div');
					box(wing, left, px * 0.3, px * 0.22, px * 0.4);
					wing.style.clipPath = 'polygon(' + polygon + ')';
					wing.style.backgroundImage = 'linear-gradient(135deg, ' + hsl(s.hue2, s.sat, s.light + 20) + ', ' + hsl(s.hue2, s.sat, s.light - 8) + ')';
					holder.append(wing);
				}

				box(body, px * 0.2, px * 0.2, px * 0.6, px * 0.6);
				body.style.borderRadius = '50%';
				shade(body, px, true);
				break;
			}

			default:
				box(body, px * 0.12, px * 0.1, px * 0.76, px * 0.76);
				body.style.borderRadius = '50%';
				shade(body, px, true);
				break;
		}

		if (s.shape === 'hex') {
			// A clipped body can't carry an inner shadow, so a darker rim comes from one more gradient on top.
			body.style.backgroundImage = 'radial-gradient(circle at 50% 50%, rgba(0, 0, 0, 0) 58%, rgba(0, 0, 0, 0.28) 100%), ' + body.style.backgroundImage;
			body.style.backgroundSize = 'auto, ' + body.style.backgroundSize;
		}

		gloss(body, s.shape === 'bean' ? px * 0.84 : px * 0.76);
		body.style.overflow = 'hidden';
		holder.append(body);
		return holder;
	}

	const Candy = { spec, make, shapes: SHAPES, patterns: PATTERNS, hash };

	// A candy page (icon.html): <body data-candy-icon> draws one candy for ?seed= at ?size= and nothing else, on a transparent page.
	function page() {
		const body = document.body;

		if (!body || !body.hasAttribute('data-candy-icon')) {
			return;
		}

		const query = new URLSearchParams(location.search);
		const size = Math.max(16, Math.min(1024, parseInt(query.get('size') || '128', 10) || 128));

		for (const element of [document.documentElement, body]) {
			element.style.margin = '0';
			element.style.padding = '0';
			element.style.background = 'transparent';
			element.style.overflow = 'hidden';
		}

		body.style.width = size + 'px';
		body.style.height = size + 'px';
		body.append(make(query.get('seed') || '', size));
	}

	root.Candy = Candy;
	page();
})(typeof window === 'undefined' ? globalThis : window);
