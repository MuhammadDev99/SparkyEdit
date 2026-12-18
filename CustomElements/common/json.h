// Minimal JSON parser, enough for the editor's one-line request.
#pragma once
#include <cstdlib>
#include <map>
#include <stdexcept>
#include <string>
#include <vector>

struct JVal {
    enum T { Null, Bool, Num, Str, Arr, Obj } t = Null;
    bool b = false;
    double n = 0;
    std::string s;
    std::vector<JVal> a;
    std::map<std::string, JVal> o;

    const JVal* get(const char* k) const {
        if (t != Obj) return nullptr;
        auto it = o.find(k);
        return it == o.end() ? nullptr : &it->second;
    }
    double num(double def) const {
        if (t == Num) return n;
        if (t == Bool) return b ? 1.0 : 0.0;
        return def;
    }
    bool boolean(bool def) const {
        if (t == Bool) return b;
        if (t == Num) return n != 0.0;
        return def;
    }
    // Array element as a number (vectors / colors).
    double at(size_t i, double def) const { return (t == Arr && i < a.size()) ? a[i].num(def) : def; }
};

class JsonParser {
public:
    explicit JsonParser(const std::string& text) : s_(text) {}
    JVal parse() {
        JVal v = value();
        ws();
        return v;
    }

private:
    const std::string& s_;
    size_t p_ = 0;

    void ws() { while (p_ < s_.size() && (s_[p_] == ' ' || s_[p_] == '\t' || s_[p_] == '\n' || s_[p_] == '\r')) p_++; }
    [[noreturn]] void fail(const char* m) { throw std::runtime_error(std::string("json: ") + m); }

    JVal value() {
        ws();
        if (p_ >= s_.size()) fail("unexpected end");
        char c = s_[p_];
        if (c == '{') return object();
        if (c == '[') return array();
        if (c == '"') { JVal v; v.t = JVal::Str; v.s = str(); return v; }
        if (c == 't' && s_.compare(p_, 4, "true") == 0)  { p_ += 4; JVal v; v.t = JVal::Bool; v.b = true;  return v; }
        if (c == 'f' && s_.compare(p_, 5, "false") == 0) { p_ += 5; JVal v; v.t = JVal::Bool; v.b = false; return v; }
        if (c == 'n' && s_.compare(p_, 4, "null") == 0)  { p_ += 4; return JVal(); }
        return number();
    }
    JVal number() {
        const char* start = s_.c_str() + p_;
        char* end = nullptr;
        double d = strtod(start, &end);
        if (end == start) fail("bad number");
        p_ += (size_t)(end - start);
        JVal v; v.t = JVal::Num; v.n = d;
        return v;
    }
    std::string str() {
        std::string out;
        p_++; // opening quote
        while (p_ < s_.size() && s_[p_] != '"') {
            char c = s_[p_++];
            if (c == '\\' && p_ < s_.size()) {
                char e = s_[p_++];
                switch (e) {
                    case 'n': out += '\n'; break;
                    case 't': out += '\t'; break;
                    case 'r': out += '\r'; break;
                    case 'u': out += '?'; p_ = (p_ + 4 <= s_.size()) ? p_ + 4 : s_.size(); break;
                    default: out += e; break;
                }
            } else {
                out += c;
            }
        }
        if (p_ >= s_.size()) fail("unterminated string");
        p_++; // closing quote
        return out;
    }
    JVal array() {
        JVal v; v.t = JVal::Arr;
        p_++;
        ws();
        if (p_ < s_.size() && s_[p_] == ']') { p_++; return v; }
        while (true) {
            v.a.push_back(value());
            ws();
            if (p_ >= s_.size()) fail("unterminated array");
            if (s_[p_] == ',') { p_++; continue; }
            if (s_[p_] == ']') { p_++; break; }
            fail("expected , or ]");
        }
        return v;
    }
    JVal object() {
        JVal v; v.t = JVal::Obj;
        p_++;
        ws();
        if (p_ < s_.size() && s_[p_] == '}') { p_++; return v; }
        while (true) {
            ws();
            if (p_ >= s_.size() || s_[p_] != '"') fail("expected key");
            std::string k = str();
            ws();
            if (p_ >= s_.size() || s_[p_] != ':') fail("expected :");
            p_++;
            v.o[k] = value();
            ws();
            if (p_ >= s_.size()) fail("unterminated object");
            if (s_[p_] == ',') { p_++; continue; }
            if (s_[p_] == '}') { p_++; break; }
            fail("expected , or }");
        }
        return v;
    }
};
