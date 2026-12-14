use serde_json::{Map, Number, Value};

#[derive(Debug, Clone, PartialEq)]
pub enum Scalar {
    Null,
    Bool(bool),
    Int(i64),
    Uint(u64),
    Float(f64),
    String(String),
}

impl Scalar {
    pub fn from_json(value: &Value) -> Option<Self> {
        match value {
            Value::Null => Some(Self::Null),
            Value::Bool(value) => Some(Self::Bool(*value)),
            Value::Number(number) => {
                if let Some(value) = number.as_i64() {
                    Some(Self::Int(value))
                } else if let Some(value) = number.as_u64() {
                    Some(Self::Uint(value))
                } else {
                    number.as_f64().map(|value| {
                        if value.is_finite() {
                            Self::Float(value)
                        } else {
                            Self::Null
                        }
                    })
                }
            }
            Value::String(value) => Some(Self::String(value.clone())),
            Value::Array(_) | Value::Object(_) => None,
        }
    }

    pub fn to_json(&self) -> Value {
        match self {
            Self::Null => Value::Null,
            Self::Bool(value) => Value::Bool(*value),
            Self::Int(value) => Value::from(*value),
            Self::Uint(value) => Value::from(*value),
            Self::Float(value) => Number::from_f64(*value).map_or(Value::Null, Value::Number),
            Self::String(value) => Value::String(value.clone()),
        }
    }

    pub fn as_f64(&self) -> Option<f64> {
        match self {
            Self::Int(value) => Some(*value as f64),
            Self::Uint(value) => Some(*value as f64),
            Self::Float(value) => Some(*value),
            _ => None,
        }
    }

    pub fn as_u64(&self) -> Option<u64> {
        match self {
            Self::Uint(value) => Some(*value),
            Self::Int(value) if *value >= 0 => Some(*value as u64),
            Self::Float(value) if *value >= 0.0 => Some(*value as u64),
            _ => None,
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Self::String(value) => Some(value),
            _ => None,
        }
    }

    pub fn is_unknown(&self) -> bool {
        matches!(self, Self::Null)
    }
}

/// A protocol-boundary entity with typed scalar values.
///
/// Field names are strings because order/trade/position payloads are open by
/// contract, but values never become `serde_json::Value` inside the state.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct Entity {
    fields: std::collections::BTreeMap<String, Scalar>,
}

impl Entity {
    pub fn with_defaults(defaults: &[(&str, Scalar)]) -> Self {
        let mut fields = std::collections::BTreeMap::new();
        for (name, value) in defaults {
            fields.insert((*name).to_string(), value.clone());
        }
        Self { fields }
    }

    pub fn insert(&mut self, name: impl Into<String>, value: Scalar) {
        self.fields.insert(name.into(), value);
    }

    pub fn get(&self, name: &str) -> Option<&Scalar> {
        self.fields.get(name)
    }

    pub fn get_f64(&self, name: &str) -> Option<f64> {
        self.fields.get(name).and_then(Scalar::as_f64)
    }

    pub fn get_u64(&self, name: &str) -> Option<u64> {
        self.fields.get(name).and_then(Scalar::as_u64)
    }

    pub fn get_str(&self, name: &str) -> Option<&str> {
        self.fields.get(name).and_then(Scalar::as_str)
    }

    /// Merge typed scalar fields directly into this entity.
    pub fn merge_scalars(
        &mut self,
        patch: &std::collections::BTreeMap<String, Scalar>,
    ) -> std::collections::BTreeSet<String> {
        let mut changed = std::collections::BTreeSet::new();
        for (name, scalar) in patch {
            if self.fields.get(name) != Some(scalar) {
                self.fields.insert(name.clone(), scalar.clone());
                changed.insert(name.clone());
            }
        }
        changed
    }

    /// Merge a JSON object patch into this entity. Returns the changed field
    /// names. Nested values are ignored because the frozen entity schema only
    /// contains scalar fields.
    pub fn merge_patch(
        &mut self,
        patch: &Map<String, Value>,
    ) -> std::collections::BTreeSet<String> {
        let mut changed = std::collections::BTreeSet::new();
        for (name, value) in patch {
            let Some(scalar) = Scalar::from_json(value) else {
                continue;
            };
            if self.fields.get(name) != Some(&scalar) {
                self.fields.insert(name.clone(), scalar);
                changed.insert(name.clone());
            }
        }
        changed
    }

    pub fn to_json(&self) -> Value {
        let mut out = Map::new();
        for (name, value) in &self.fields {
            out.insert(name.clone(), value.to_json());
        }
        Value::Object(out)
    }

    pub fn keys(&self) -> impl Iterator<Item = &String> {
        self.fields.keys()
    }
}

pub fn object(value: &Value) -> Option<&Map<String, Value>> {
    value.as_object()
}

pub fn null() -> Scalar {
    Scalar::Null
}

pub fn string(value: &str) -> Scalar {
    Scalar::String(value.to_string())
}

pub fn uint(value: u64) -> Scalar {
    Scalar::Uint(value)
}
