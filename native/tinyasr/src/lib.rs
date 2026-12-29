//! Простой C-интерфейс к TinyASR для C#. Ошибка внутри библиотеки не роняет программу: функции возвращают код.
use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};
use tinyasr::{Event, Files, Models, Options, Session, Word};

pub struct Asr {
    // Порядок важен: сеанс ссылается на модель и должен исчезнуть раньше неё.
    session: Option<Session<'static>>,
    models: Box<Models>,
    done: Vec<Word>,
    open: Vec<Word>,
    out: CString,
}

fn text(p: *const c_char) -> Option<String> {
    if p.is_null() { return None; }
    unsafe { CStr::from_ptr(p) }.to_str().ok().map(str::to_owned)
}

/// Загружает модель (.tzf) и детектор речи (.onnx). null — не получилось.
#[unsafe(no_mangle)]
pub extern "C" fn ktc_load(asr: *const c_char, vad: *const c_char, threads: u32) -> *mut Asr {
    catch_unwind(|| {
        let asr = std::fs::read(text(asr)?).ok()?;
        let vad = std::fs::read(text(vad)?).ok()?;
        let mut m = Models::load(Files { asr: &asr, vad: &vad }).ok()?;
        m.set_threads(threads as usize);
        let mut a = Box::new(Asr { session: None, models: Box::new(m), done: vec![], open: vec![], out: CString::default() });
        start(&mut a).then(|| Box::into_raw(a))
    }).ok().flatten().unwrap_or(std::ptr::null_mut())
}

fn start(a: &mut Asr) -> bool {
    a.session = None;
    a.done.clear();
    a.open.clear();
    // Модель лежит в Box и живёт дольше сеанса (см. порядок полей), адрес её не меняется.
    let m: &'static Models = unsafe { &*(a.models.as_ref() as *const Models) };
    a.session = Session::new(m, "ru", Options { low_cpu: true, ..Options::default() }).ok();
    a.session.is_some()
}

fn take(a: &mut Asr, ev: Vec<Event>) -> i32 {
    let changed = !ev.is_empty();
    for e in ev {
        match e {
            Event::Commit(w) => a.done.extend(w),
            Event::Replace(w) => a.done = w,
            Event::Partial { open, tail } => { a.open = open; a.open.extend(tail); }
            _ => {}
        }
    }
    changed as i32
}

/// Новая страница: забыть услышанное. 1 — готово, -1 — ошибка.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ktc_reset(a: *mut Asr) -> i32 {
    let Some(a) = (unsafe { a.as_mut() }) else { return -1 };
    catch_unwind(AssertUnwindSafe(|| if start(a) { 1 } else { -1 })).unwrap_or(-1)
}

/// Звук 16 кГц, моно, 16 бит. 1 — слова изменились, 0 — нет, -1 — ошибка.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ktc_push(a: *mut Asr, pcm: *const i16, n: usize) -> i32 {
    let Some(a) = (unsafe { a.as_mut() }) else { return -1 };
    if pcm.is_null() { return -1; }
    catch_unwind(AssertUnwindSafe(|| {
        let x: Vec<f32> = unsafe { std::slice::from_raw_parts(pcm, n) }.iter().map(|&v| v as f32 / 32768.0).collect();
        let Some(s) = a.session.as_mut() else { return -1 };
        let ev = s.push(&x);
        take(a, ev)
    })).unwrap_or(-1)
}

/// Конец звука: дочитать всё, что осталось. Дальше нужен ktc_reset.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ktc_finish(a: *mut Asr) -> i32 {
    let Some(a) = (unsafe { a.as_mut() }) else { return -1 };
    catch_unwind(AssertUnwindSafe(|| {
        let Some(s) = a.session.as_mut() else { return -1 };
        let ev = s.finish();
        let r = take(a, ev);
        a.open.clear();
        r
    })).unwrap_or(-1)
}

/// Все слова с начала страницы, UTF-8: «f» или «p» (окончательное или ещё нет), слово, начало и конец в секундах.
/// Строка живёт до следующего вызова.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ktc_words(a: *mut Asr) -> *const c_char {
    let Some(a) = (unsafe { a.as_mut() }) else { return std::ptr::null() };
    catch_unwind(AssertUnwindSafe(|| {
        let mut s = String::new();
        for (k, list) in [("f", &a.done), ("p", &a.open)] {
            for w in list {
                let t = w.text.replace(['\t', '\n', '\0'], " ");
                s.push_str(&format!("{k}\t{t}\t{:.2}\t{:.2}\n", w.start, w.end));
            }
        }
        a.out = CString::new(s).unwrap_or_default();
        a.out.as_ptr()
    })).unwrap_or(std::ptr::null())
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ktc_free(a: *mut Asr) {
    if !a.is_null() { let _ = catch_unwind(AssertUnwindSafe(|| drop(unsafe { Box::from_raw(a) }))); }
}
